// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Operators;

/// <summary>
/// Layer A coverage for the "Equatable enum-as-class" lowering gap
/// (Defect 2: Equatable enums with associated values lowering to reference equality).
///
/// Equatable enums with associated values lower to a C# class. Before the
/// EnumEqualityMethodsWriter bridge, those classes inherited reference equality
/// from <see cref="object"/>, so two structurally identical instances compared
/// unequal and the synthesized Swift <c>==</c> was silently dropped.
///
/// These tests assert the projection at three layers:
///   * .NET reference equality is replaced by Swift's <c>==</c>.
///   * <c>GetHashCode()</c> agrees with <c>Equals()</c>.
///   * The C# operator and IEquatable&lt;T&gt; surfaces both call into Swift.
/// </summary>
public class EnumEqualityTests : TestBase
{
    public EnumEqualityTests(TestResults results) : base(results) { }

    public void TestEqualPayloadEnumValuesAreEqual()
    {
        using var seven = TestLibFunctions.EquatablePayloadInteger(7);
        foreach (var (value, equal) in new[] { (7, true), (8, false) })
        {
            using var other = TestLibFunctions.EquatablePayloadInteger(value);
            AssertEqual(equal, seven.Equals(other), $"Integer(7) versus Integer({value}): Equals");
            AssertEqual(equal, seven == other, $"Integer(7) versus Integer({value}): operator ==");
            AssertEqual(!equal, seven != other, $"Integer(7) versus Integer({value}): operator !=");
            AssertEqual(equal, TestLibFunctions.EquatablePayloadEnumSwiftEquals(seven, other),
                $"Integer(7) versus Integer({value}): Swift equality");
            if (equal)
                AssertEqual(seven.GetHashCode(), other.GetHashCode(), "Equal integer payloads share a hash");
        }
    }

    public void TestDifferentCasesAreNotEqual()
    {
        using var integer = TestLibFunctions.EquatablePayloadInteger(7);
        using var labelled = TestLibFunctions.EquatablePayloadLabelled("seven", 7);
        using var empty = TestLibFunctions.GetEquatablePayloadEmpty();
        AssertTrue(empty is IEquatable<EquatablePayloadEnum>, "Empty payload enum exposes IEquatable<T>");
        AssertFalse(integer.Equals(labelled), "Integer versus Labelled: cases compare unequal");
        AssertFalse(labelled.Equals(empty), "Labelled versus Empty: cases compare unequal");
        AssertFalse(empty.Equals(integer), "Empty versus Integer: cases compare unequal");
    }

    public void TestLabelledPayloadEqualityRoundTrips()
    {
        var a = TestLibFunctions.EquatablePayloadLabelled("alpha", 3);
        var b = TestLibFunctions.EquatablePayloadLabelled("alpha", 3);
        var c = TestLibFunctions.EquatablePayloadLabelled("beta", 3);
        var d = TestLibFunctions.EquatablePayloadLabelled("alpha", 4);

        AssertTrue(a == b, "Identical labelled payloads must be ==");
        AssertTrue(a != c, "Different name field must be !=");
        AssertTrue(a != d, "Different count field must be !=");
        AssertEqual(a.GetHashCode(), b.GetHashCode(), "Equal labelled payloads share a hash");
    }
}
