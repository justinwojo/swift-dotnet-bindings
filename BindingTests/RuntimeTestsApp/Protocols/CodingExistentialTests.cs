// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using Swift.Runtime;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Protocols;

/// <summary>
/// Pairs with <c>BindingTests/Sources/SwiftBindingsTestLib/Protocols/CodingExistentials.swift</c>.
/// A Swift-vended <c>any Encodable</c> / <c>any Decodable</c> arrives as the runtime's coding carrier
/// (<see cref="SwiftEncodableExistential"/> / <see cref="SwiftDecodableExistential"/>), which owns the
/// existential and implements the marker interface, so it can be passed back to Swift. Each test
/// covers one position: a plain result, an optional result, a protocol requirement's result on the
/// proxy and on a C# implementation, and a parameter. The tracked tests count the Swift instances
/// so the +1 a result carries is released exactly once.
/// </summary>
public class CodingExistentialTests : TestBase
{
    public CodingExistentialTests(TestResults results) : base(results) { }

    private static void DrainFinalizers()
    {
        for (int i = 0; i < 4; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
        GC.Collect();
    }

    private static string ValueJSON(int value) => $"{{\"value\":{value}}}";

    public void TestAnEncodableResultRoundTripsThroughJSONEncoder()
    {
        for (int i = 0; i < 16; i++)
        {
            using var carrier = (SwiftEncodableExistential)TestLibFunctions.CodingMakeTrackedEncodable(value: i);
            AssertFalse(carrier.IsDisposed, $"iter {i}: a fresh carrier is live");
            AssertEqual(ValueJSON(i), TestLibFunctions.CodingEncodedExistentialJSON(carrier),
                $"iter {i}: JSONEncoder encodes the vended class with its own witness");
            AssertEqual(ValueJSON(i), TestLibFunctions.CodingEncodedExistentialJSON(carrier),
                $"iter {i}: a borrowed pass leaves the carrier usable");
        }
    }

    public void TestADisposedEncodableResultReleasesTheValueOnce()
    {
        DrainFinalizers();
        LifetimeTracker.Reset();

        LifetimeTracker.RunIsolated(() =>
        {
            for (int i = 0; i < 50; i++)
            {
                var carrier = (SwiftEncodableExistential)TestLibFunctions.CodingMakeTrackedEncodable(value: i);
                AssertEqual(ValueJSON(i), TestLibFunctions.CodingEncodedExistentialJSON(carrier), $"iter {i}: encode");
                carrier.Dispose();
                carrier.Dispose();
                AssertTrue(carrier.IsDisposed, $"iter {i}: disposed");
            }
            LifetimeTracker.AssertLiveCount(0, "each disposed carrier released its value");
        });
        DrainFinalizers();

        LifetimeTracker.AssertNoLeaks("a disposed `any Encodable` carrier must release its value exactly once");
    }

    public void TestAnUndisposedEncodableResultIsReleasedByItsFinalizer()
    {
        DrainFinalizers();
        LifetimeTracker.Reset();

        LifetimeTracker.RunIsolated(() =>
        {
            for (int i = 0; i < 50; i++)
            {
                var carrier = TestLibFunctions.CodingMakeTrackedEncodable(value: i);
                AssertEqual(ValueJSON(i), TestLibFunctions.CodingEncodedExistentialJSON(carrier), $"iter {i}: encode");
            }
        });
        DrainFinalizers();

        LifetimeTracker.AssertNoLeaks("an undisposed `any Encodable` carrier must release its value from the finalizer");
    }

    public void TestADisposedCarrierIsRefusedBeforeSwift()
    {
        var carrier = (SwiftEncodableExistential)TestLibFunctions.CodingMakeTrackedEncodable(value: 3);
        carrier.Dispose();
        AssertThrows<ObjectDisposedException>(() => TestLibFunctions.CodingEncodedExistentialJSON(carrier),
            "a released existential is never handed to Swift");
    }

    public void TestTheCarrierRefusesACSharpImplementation()
    {
        AssertThrows<NotSupportedException>(() => new SwiftEncodableExistential(new CSharpEncodable()),
            "a C# ISwiftEncodable has no Swift conformance to carry");
        AssertThrows<NotSupportedException>(() => new SwiftDecodableExistential(new CSharpDecodable()),
            "a C# ISwiftDecodable has no Swift conformance to carry");
        AssertThrows<NotSupportedException>(() => TestLibFunctions.CodingOptionalEncodedJSON(new CSharpEncodable()),
            "an optional parameter refuses it too, before Swift");
    }

    public void TestAnOptionalEncodableResultAndArgument()
    {
        DrainFinalizers();
        LifetimeTracker.Reset();

        LifetimeTracker.RunIsolated(() =>
        {
            for (int i = -4; i < 12; i++)
            {
                var result = TestLibFunctions.CodingMakeOptionalEncodable(value: i);
                if (i < 0)
                {
                    AssertNull(result, $"iter {i}: Swift returned nil");
                    AssertEqual("nil", TestLibFunctions.CodingOptionalEncodedJSON(result), $"iter {i}: nil passed back");
                    continue;
                }
                using var carrier = result as SwiftEncodableExistential;
                AssertNotNull(carrier, $"iter {i}: a value arrives as the carrier");
                AssertEqual(ValueJSON(i), TestLibFunctions.CodingOptionalEncodedJSON(carrier), $"iter {i}: as an optional argument");
                AssertEqual(ValueJSON(i), TestLibFunctions.CodingEncodedExistentialJSON(carrier!), $"iter {i}: as a plain argument");
            }
        });
        DrainFinalizers();

        LifetimeTracker.AssertNoLeaks("an optional `any Encodable` result must be released once");
    }

    public void TestADecodableResultDecodesAsItsDynamicType()
    {
        DrainFinalizers();
        LifetimeTracker.Reset();

        LifetimeTracker.RunIsolated(() =>
        {
            for (int i = 0; i < 16; i++)
            {
                using var carrier = (SwiftDecodableExistential)TestLibFunctions.CodingMakeDecodable(value: i);
                AssertEqual(40 + i, TestLibFunctions.CodingDecodeAsDynamicType(carrier, json: ValueJSON(40 + i)),
                    $"iter {i}: Swift decodes through the vended type's own init(from:)");
                AssertEqual(-1, TestLibFunctions.CodingDecodeAsDynamicType(carrier, json: "{}"),
                    $"iter {i}: a missing key fails in the vended type's decoder");
            }

            AssertNull(TestLibFunctions.CodingMakeOptionalDecodable(value: -1), "an optional nil");
            using var some = TestLibFunctions.CodingMakeOptionalDecodable(value: 2) as SwiftDecodableExistential;
            AssertNotNull(some, "an optional value arrives as the carrier");
            AssertEqual(7, TestLibFunctions.CodingDecodeAsDynamicType(some!, json: ValueJSON(7)), "the optional result passed back");
        });
        DrainFinalizers();

        LifetimeTracker.AssertNoLeaks("an `any Decodable` result must be released once");
    }

    public void TestARequirementResultThroughASwiftVendedConformer()
    {
        DrainFinalizers();
        LifetimeTracker.Reset();

        LifetimeTracker.RunIsolated(() =>
        {
            var vendor = TestLibFunctions.GetCodingMakePayloadVendor();
            for (int i = 0; i < 16; i++)
            {
                using var payload = (SwiftEncodableExistential)vendor.Payload(i);
                AssertEqual(ValueJSON(2 * i), TestLibFunctions.CodingEncodedExistentialJSON(payload), $"iter {i}: payload(_:) through the proxy");

                using var optional = vendor.OptionalPayload(i) as SwiftEncodableExistential;
                AssertNotNull(optional, $"iter {i}: optionalPayload(_:) value");
                AssertEqual(ValueJSON(3 * i), TestLibFunctions.CodingOptionalEncodedJSON(optional), $"iter {i}: optionalPayload(_:) through the proxy");
                AssertNull(vendor.OptionalPayload(-1 - i), $"iter {i}: optionalPayload(_:) nil");

                AssertEqual(ValueJSON(2 * i), TestLibFunctions.CodingVendedPayloadJSON(vendor, seed: i), $"iter {i}: what Swift reads through the protocol");
            }
            (vendor as IDisposable)?.Dispose();

            // The class's `payload(_:)` is `PayloadMethod` (`Payload` is the object's handle); the
            // interface member forwards to it.
            using var direct = new CodingPayloadVendor();
            using var directPayload = (SwiftEncodableExistential)direct.PayloadMethod(5);
            AssertEqual(ValueJSON(10), TestLibFunctions.CodingEncodedExistentialJSON(directPayload), "the conforming class's own member");
            using var viaInterface = (SwiftEncodableExistential)((ICodingPayloadVending)direct).Payload(6);
            AssertEqual(ValueJSON(12), TestLibFunctions.CodingEncodedExistentialJSON(viaInterface), "the conforming class through its interface");
        });
        DrainFinalizers();

        LifetimeTracker.AssertNoLeaks("a requirement's `any Encodable` result must be released once");
    }

    public void TestARequirementResultFromACSharpConformer()
    {
        DrainFinalizers();
        LifetimeTracker.Reset();

        LifetimeTracker.RunIsolated(() =>
        {
            var vendor = new CSharpPayloadVendor();
            for (int i = 0; i < 16; i++)
            {
                // The C# witness hands Swift a carrier it got from Swift; Swift encodes that value.
                AssertEqual(ValueJSON(i + 1), TestLibFunctions.CodingVendedPayloadJSON(vendor, seed: i),
                    $"iter {i}: a Swift-vended carrier returned from a C# witness");
            }
            using var point = new CodingPoint(x: 4, y: 9);
            vendor.Fixed = point;
            AssertEqual("{\"x\":4,\"y\":9}", TestLibFunctions.CodingVendedPayloadJSON(vendor, seed: 0),
                "a bound conformer returned from a C# witness");
            vendor.Fixed = null;
        });
        DrainFinalizers();

        LifetimeTracker.AssertNoLeaks("a carrier returned from a C# witness must be released once on each side");
    }

    private sealed class CSharpEncodable : global::Swift.ISwiftEncodable { }

    private sealed class CSharpDecodable : global::Swift.ISwiftDecodable { }

    private sealed class CSharpPayloadVendor : ICodingPayloadVending
    {
        public global::Swift.ISwiftEncodable? Fixed { get; set; }

        public global::Swift.ISwiftEncodable Payload(int seed)
            => Fixed ?? TestLibFunctions.CodingMakeTrackedEncodable(value: seed + 1);

        public global::Swift.ISwiftEncodable? OptionalPayload(int seed)
            => seed < 0 ? null : Payload(seed);
    }
}
