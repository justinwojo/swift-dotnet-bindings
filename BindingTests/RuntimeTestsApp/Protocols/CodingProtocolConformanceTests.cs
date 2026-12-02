// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Protocols;

/// <summary>
/// Pairs with <c>BindingTests/Sources/SwiftBindingsTestLib/Protocols/CodingProtocolConformances.swift</c>.
/// <para>A type conforming to <c>Encodable</c> or <c>Decodable</c> declares the runtime's marker
/// interfaces <see cref="global::Swift.ISwiftEncodable"/> / <see cref="global::Swift.ISwiftDecodable"/>, and a value typed by one
/// boxes into a Swift existential through that conformance, so Swift encodes it with the type's own
/// witness. A protocol refining <c>Codable</c> inherits both markers.</para>
/// <para>The second half covers protocol requirements Swift satisfies with an extension default:
/// called through the C# interface on a conformer the binding wraps, the requirement runs the
/// witness Swift chose — the default where the type leans on it, never a same-named method whose
/// argument label differs (an overload in Swift, not the witness).</para>
/// </summary>
public class CodingProtocolConformanceTests : TestBase
{
    public CodingProtocolConformanceTests(TestResults results) : base(results) { }

    public void TestCodingConformersDeclareTheMarkerInterfaces()
    {
        AssertTrue(typeof(global::Swift.ISwiftEncodable).IsAssignableFrom(typeof(CodingPoint)), "CodingPoint is ISwiftEncodable");
        AssertTrue(typeof(global::Swift.ISwiftDecodable).IsAssignableFrom(typeof(CodingPoint)), "CodingPoint is ISwiftDecodable");
        AssertTrue(typeof(global::Swift.ISwiftEncodable).IsAssignableFrom(typeof(CodingLabel)), "CodingLabel is ISwiftEncodable");
        AssertTrue(typeof(global::Swift.ISwiftDecodable).IsAssignableFrom(typeof(CodingLabel)), "CodingLabel is ISwiftDecodable");

        AssertTrue(typeof(global::Swift.ISwiftEncodable).IsAssignableFrom(typeof(EncodeOnlyStamp)), "EncodeOnlyStamp is ISwiftEncodable");
        AssertFalse(typeof(global::Swift.ISwiftDecodable).IsAssignableFrom(typeof(EncodeOnlyStamp)), "EncodeOnlyStamp is not ISwiftDecodable");
        AssertTrue(typeof(global::Swift.ISwiftEncodable).IsAssignableFrom(typeof(EncodeOnlyTag)), "EncodeOnlyTag is ISwiftEncodable");
        AssertFalse(typeof(global::Swift.ISwiftDecodable).IsAssignableFrom(typeof(EncodeOnlyTag)), "EncodeOnlyTag is not ISwiftDecodable");

        AssertTrue(typeof(global::Swift.ISwiftDecodable).IsAssignableFrom(typeof(DecodeOnlyStamp)), "DecodeOnlyStamp is ISwiftDecodable");
        AssertFalse(typeof(global::Swift.ISwiftEncodable).IsAssignableFrom(typeof(DecodeOnlyStamp)), "DecodeOnlyStamp is not ISwiftEncodable");
        AssertTrue(typeof(global::Swift.ISwiftDecodable).IsAssignableFrom(typeof(DecodeOnlyTag)), "DecodeOnlyTag is ISwiftDecodable");
        AssertFalse(typeof(global::Swift.ISwiftEncodable).IsAssignableFrom(typeof(DecodeOnlyTag)), "DecodeOnlyTag is not ISwiftEncodable");
    }

    public void TestARefiningProtocolInheritsBothMarkers()
    {
        AssertTrue(typeof(global::Swift.ISwiftEncodable).IsAssignableFrom(typeof(ICodingIdentified)), "ICodingIdentified refines ISwiftEncodable");
        AssertTrue(typeof(global::Swift.ISwiftDecodable).IsAssignableFrom(typeof(ICodingIdentified)), "ICodingIdentified refines ISwiftDecodable");
        AssertTrue(typeof(ICodingIdentified).IsAssignableFrom(typeof(CodingIdentifiedRecord)), "CodingIdentifiedRecord is ICodingIdentified");
        AssertTrue(typeof(ICodingIdentified).IsAssignableFrom(typeof(CodingIdentifiedBox)), "CodingIdentifiedBox is ICodingIdentified");
    }

    public void TestAnEncodableExistentialEncodesWithTheTypesOwnWitness()
    {
        for (int i = 0; i < 8; i++)
        {
            using var point = new CodingPoint(x: 1 + i, y: 2);
            AssertEqual($"{{\"x\":{1 + i},\"y\":2}}", TestLibFunctions.CodingEncodedExistentialJSON(point), $"iter {i}: struct with both coding conformances");

            using var stamp = new EncodeOnlyStamp(value: 40 + i);
            AssertEqual($"{{\"value\":{40 + i}}}", TestLibFunctions.CodingEncodedExistentialJSON(stamp), $"iter {i}: Encodable-only struct");

            using var label = new CodingLabel(text: "label" + i);
            AssertEqual($"{{\"text\":\"label{i}\"}}", TestLibFunctions.CodingEncodedExistentialJSON(label), $"iter {i}: class with both coding conformances");

            using var tag = new EncodeOnlyTag(name: "tag" + i);
            AssertEqual($"{{\"name\":\"tag{i}\"}}", TestLibFunctions.CodingEncodedExistentialJSON(tag), $"iter {i}: Encodable-only class");
        }
    }

    public void TestARefiningConformerEncodesThroughTheMarker()
    {
        using var record = new CodingIdentifiedRecord(codingID: 7, note: "n");
        AssertEqual("{\"codingID\":7,\"note\":\"n\"}", TestLibFunctions.CodingEncodedExistentialJSON(record), "the refining struct encodes as Encodable");
        using var box = new CodingIdentifiedBox(codingID: 9);
        AssertEqual("{\"codingID\":9}", TestLibFunctions.CodingEncodedExistentialJSON(box), "the refining class encodes as Encodable");
    }

    public void TestAnEncodableResultIsTheRuntimeCarrier()
    {
        // The marker interface has no class of its own; a Swift-vended value arrives as the runtime's
        // coding carrier, which owns the existential and can be handed back where Swift takes one.
        for (int i = 0; i < 8; i++)
        {
            var result = TestLibFunctions.CodingMakeEncodable(value: i);
            var carrier = result as global::Swift.Runtime.SwiftEncodableExistential;
            AssertNotNull(carrier, $"iter {i}: the result is the runtime's Encodable carrier");
            using (carrier)
            {
                AssertEqual($"{{\"x\":{i},\"y\":{i + 1}}}", TestLibFunctions.CodingEncodedExistentialJSON(result),
                    $"iter {i}: passed back, Swift encodes it with the vended type's own witness");
            }
        }
    }

    public void TestACSharpAuthoredMarkerIsRefusedBeforeSwift()
    {
        // The marker carries no Swift conformance; only a type the binding wraps, or a value Swift
        // vended, can be boxed as the Encodable existential.
        AssertThrows<NotSupportedException>(() => TestLibFunctions.CodingEncodedExistentialJSON(new CSharpEncodable()),
            "a C# implementation of ISwiftEncodable has no Swift conformance to box");
    }

    public void TestARefiningProtocolRequirementReadsThroughTheExistential()
    {
        using var record = new CodingIdentifiedRecord(codingID: 12, note: "r");
        using var box = new CodingIdentifiedBox(codingID: 13);
        AssertEqual(12, TestLibFunctions.CodingIdentifiedID(record), "struct conformer");
        AssertEqual(13, TestLibFunctions.CodingIdentifiedID(box), "class conformer");
    }

    public void TestASwiftVendedRefiningExistentialRoundTrips()
    {
        for (int i = 0; i < 8; i++)
        {
            var made = TestLibFunctions.CodingIdentifiedMake(codingID: 20 + i);
            AssertEqual(20 + i, made.CodingID, $"iter {i}: the requirement reads through the existential");
            AssertEqual(20 + i, TestLibFunctions.CodingIdentifiedID(made), $"iter {i}: passed back as the refining existential");
            AssertEqual($"{{\"codingID\":{20 + i},\"note\":\"made\"}}", TestLibFunctions.CodingIdentifiedJSON(made),
                $"iter {i}: Swift encodes it with the record's own witness");
        }
    }

    public void TestASwiftVendedRefiningExistentialPassesAsTheEncodableExistential()
    {
        // Passing `any CodingIdentified` where `any Encodable` is expected needs the value's Encodable
        // witness table, which the runtime finds through the Encodable descriptor it registers for its
        // coding marker; Swift then encodes the value with the record's own witness.
        for (int i = 0; i < 8; i++)
        {
            var made = TestLibFunctions.CodingIdentifiedMake(codingID: 5 + i);
            AssertEqual($"{{\"codingID\":{5 + i},\"note\":\"made\"}}", TestLibFunctions.CodingEncodedExistentialJSON(made),
                $"iter {i}: the refining existential, retargeted to Encodable");
            AssertEqual(5 + i, TestLibFunctions.CodingIdentifiedID(made), $"iter {i}: the value is still usable afterwards");
        }
    }

    public void TestACSharpImplementationOfACodableRefiningProtocolIsRefusedBeforeSwift()
    {
        // The refining protocol's proxy is read-only: Swift would accept a C# carrier for it and encode
        // it as `{}`, so the binding refuses instead.
        AssertThrows<NotSupportedException>(() => TestLibFunctions.CodingIdentifiedID(new CSharpIdentified()),
            "a C# implementation has no encode(to:) for Swift to call");
        AssertThrows<NotSupportedException>(() => TestLibFunctions.CodingIdentifiedJSON(new CSharpIdentified()),
            "the refusal comes before Swift could encode an empty carrier");
    }

    // ─── Requirements witnessed by a protocol-extension default ───

    public void TestALabelDifferentMethodIsNotTheRequirementsWitness()
    {
        using var scaler = new LabelledWitnessScaler();
        AssertEqual(6, scaler.Scale(3), "the type's own scale(times:) doubles");
        AssertEqual(30, TestLibFunctions.LabelledWitnessScaleThroughProtocol(scaler, factor: 3),
            "Swift dispatches scale(by:) to the extension default");
        AssertEqual(30, ((ILabelledWitnessScaling)scaler).Scale(3),
            "the interface reaches the same witness Swift does, not the same-typed scale(times:)");
    }

    public void TestAFrozenValueConformersLabelDifferentMethodIsNotTheWitness()
    {
        // The frozen conformer projects to a C# struct, which implements the requirement explicitly.
        var scaler = new LabelledWitnessFrozenScaler(offset: 1);
        AssertEqual(7, scaler.Scale(3), "the struct's own scale(times:)");
        for (int i = 0; i < 8; i++)
        {
            AssertEqual(10 * (3 + i), ((ILabelledWitnessScaling)scaler).Scale(3 + i),
                $"iter {i}: the interface reaches the extension default, as Swift does");
            AssertEqual(10 * (3 + i), TestLibFunctions.LabelledWitnessScaleThroughProtocol(scaler, factor: 3 + i),
                $"iter {i}: what Swift returns through the protocol");
        }
    }

    public void TestTheLabelMatchedOverloadIsTheWitness()
    {
        using var picker = new LabelledWitnessPicker();
        AssertEqual(6, ((ILabelledWitnessPicking)picker).Pick(5), "pick(first:) is the witness");
        AssertEqual(10, picker.PickSecond(5), "pick(second:) stays callable on the type");
    }

    public void TestADefaultRelyingConformerRunsSwiftsDefaultThroughTheInterface()
    {
        using var plain = new PlainGreeter();
        AssertTrue(typeof(IDefaultedGreeting).IsAssignableFrom(typeof(PlainGreeter)),
            "PlainGreeter keeps its conformance (a keyword argument label no longer hides the default)");
        IDefaultedGreeting greeting = plain;
        for (int i = 0; i < 8; i++)
            AssertEqual("hello x" + i, greeting.Greeting("x" + i), $"iter {i}: Swift's default greeting(for:)");
        AssertEqual(1, greeting.GreetingCount, "the explicit requirement on the same conformer");

        using var custom = new CustomGreeter();
        AssertEqual("hi y", ((IDefaultedGreeting)custom).Greeting("y"), "an own witness is called directly");
        AssertEqual(2, ((IDefaultedGreeting)custom).GreetingCount, "custom greeting count");
    }

    public void TestASettableDefaultPropertyForwardsBothAccessors()
    {
        using var plain = new PlainTally();
        IDefaultedTally tally = plain;
        try
        {
            for (int i = 0; i < 8; i++)
            {
                tally.Tally = 40 + i;
                AssertEqual(40 + i, tally.Tally, $"iter {i}: Swift's default getter, through the interface");
                AssertEqual(40 + i, TestLibFunctions.DefaultedTallyRead(plain), $"iter {i}: the default setter wrote where Swift reads");
            }
            AssertEqual("plain", tally.TallyLabel, "the conformer's own requirement");
        }
        finally
        {
            tally.Tally = 7;
        }
    }

    public void TestAMutatingDefaultSetterRefusesRatherThanLosingTheWrite()
    {
        using var counter = new PlainCounter(raw: 5);
        IDefaultedCounter view = counter;
        AssertEqual(10, view.Doubled, "Swift's default getter, through the interface");
        // The default setter mutates `self`; run on a temporary box, the write would vanish.
        AssertThrows<NotSupportedException>(() => view.Doubled = 30, "a mutating default setter is not forwarded");
        AssertEqual(5, counter.Raw, "the conformer is unchanged");
    }

    public void TestACSharpImplementationWithoutTheDefaultStillRefuses()
    {
        IDefaultedGreeting greeting = new CSharpGreeting();
        AssertEqual(3, greeting.GreetingCount, "the C# implementation's own member");
        AssertThrows<NotSupportedException>(() => greeting.Greeting("z"),
            "a C# implementation has no Swift conformance whose default could run");
    }

    private sealed class CSharpEncodable : global::Swift.ISwiftEncodable { }

    private sealed class CSharpIdentified : ICodingIdentified
    {
        public int CodingID => 4;
    }

    private sealed class CSharpGreeting : IDefaultedGreeting
    {
        public int GreetingCount => 3;
    }
}
