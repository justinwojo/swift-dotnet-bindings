// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Operators;

/// <summary>
/// Tests for operator overload emission: arithmetic, comparison, bitwise, unary.
/// </summary>
public class OperatorTests : TestBase
{
    public OperatorTests(TestResults results) : base(results) { }

    public void TestBinaryArithmeticOperators()
    {
        AssertEqual(30, (new ArithmeticValue(10) + new ArithmeticValue(20)).Value, "ArithmeticValue addition: 10 + 20");
        AssertEqual(18, (new ArithmeticValue(30) - new ArithmeticValue(12)).Value, "ArithmeticValue subtraction: 30 - 12");
        AssertEqual(42, (new ArithmeticValue(6) * new ArithmeticValue(7)).Value, "ArithmeticValue multiplication: 6 * 7");
        AssertEqual(25, (new ArithmeticValue(100) / new ArithmeticValue(4)).Value, "ArithmeticValue division: 100 / 4");
        AssertEqual(2, (new ArithmeticValue(17) % new ArithmeticValue(5)).Value, "ArithmeticValue remainder: 17 % 5");
    }

    // Regression coverage for the "operator-return CS0029" family: an open class whose arithmetic
    // operators return the class itself. The class instance comes back as a raw pointer on the
    // direct-call branch and must be marshalled into the projected C# class
    // (SwiftMarshal.MarshalFromSwift) or the operator body fails to compile with CS0029. The Swift
    // fixture (Vector2D) plus the regenerate-and-compile step of the compile gate is what proves
    // that return-marshalling fix end-to-end.
    //
    // A class-parent operator is a static member of the class, so the Swift callee takes the class
    // metatype in the Swift self register, and its body allocates the result from that metatype.
    // The binding reaches the operator through a native thunk that loads the class metadata into
    // that register; these round-trips are what fail (or build the result with the wrong isa) when
    // it does not.
    public void TestClassReturningOperatorAdd()
    {
        var a = new Vector2D(1.0, 2.0);
        var b = new Vector2D(3.0, 4.0);
        var result = a + b;
        AssertEqual(4.0, result.X, "1.0 + 3.0 = 4.0");
        AssertEqual(6.0, result.Y, "2.0 + 4.0 = 6.0");
        TestLogger.Info($"Vector2D add: ({result.X}, {result.Y})");
    }

    public void TestClassReturningOperatorSubtract()
    {
        var a = new Vector2D(10.0, 8.0);
        var b = new Vector2D(3.0, 5.0);
        var result = a - b;
        AssertEqual(7.0, result.X, "10.0 - 3.0 = 7.0");
        AssertEqual(3.0, result.Y, "8.0 - 5.0 = 3.0");
        TestLogger.Info($"Vector2D subtract: ({result.X}, {result.Y})");
    }

    public void TestClassReturningOperatorScalarMultiply()
    {
        var a = new Vector2D(2.0, 3.0);
        var result = a * 4.0;
        AssertEqual(8.0, result.X, "2.0 * 4.0 = 8.0");
        AssertEqual(12.0, result.Y, "3.0 * 4.0 = 12.0");
        TestLogger.Info($"Vector2D scalar multiply: ({result.X}, {result.Y})");
    }

    public void TestNumberBoxOperatorUsesMarshallingAliasAndReturnsOwnedResult()
    {
        using var value = new NumberBox(11);
        using var valueOther = new NumberBox(31);
        using var result = value + valueOther;

        AssertEqual(42, result.Value, "NumberBox operator returns the summed value");
        AssertEqual("SwiftBindingsTestLib.NumberBox", result.DynamicTypeName.ToString(),
            "NumberBox operator allocates its result from the NumberBox metatype");
        result.Payload.Dispose();
        AssertThrows<ObjectDisposedException>(() => _ = result.Value,
            "Disposing the operator result releases its owned Swift object");
        TestLogger.Info("NumberBox class operator returned and released its generated result");
    }

    public void TestNumberBoxOperatorPreservesNullAndDisposedOperandFailures()
    {
        using var live = new NumberBox(1);
        NumberBox? missing = null;
        AssertThrows<NullReferenceException>(() => _ = missing! + live,
            "A null class operand retains the existing null-reference contract");

        using var disposed = new NumberBox(2);
        disposed.Payload.Dispose();
        AssertThrows<ObjectDisposedException>(() => _ = disposed + live,
            "A disposed class operand is rejected before native execution");
        TestLogger.Info("NumberBox class operator preserved null/disposed operand behavior");
    }

    public void TestHeterogeneousClassOperatorUsesMarshallingAlias()
    {
        using var operatorValue = new OperatorValue(11);
        using var operatorValueOther = new OperatorValueOther(31);
        using var result = operatorValue + operatorValueOther;

        AssertEqual(42, result.Value,
            "Heterogeneous class operator returns the summed value through the escaped operand alias");
        TestLogger.Info("Heterogeneous class operator executed through its marshalling-base alias");
    }

    public void TestObjCRootedClassOperatorAllocatesFromItsMetatype()
    {
        // NSObject-rooted: the operator allocates its result with objc_allocWithZone from the class
        // in the self register, and the operands travel as ObjC handles.
        using var operatorValue = new ObjCOperatorValue(19);
        using var operatorValueOther = new ObjCOperatorValueOther(23);
        using var result = operatorValue + operatorValueOther;

        AssertEqual(42, result.Value, "ObjC-rooted class operator returns the summed value");
        TestLogger.Info("ObjC-rooted class operator executed and returned its result");
    }

    public void TestComparisonEquals()
    {
        var first = new ComparableValue(42);
        var same = new ComparableValue(42);
        var different = new ComparableValue(99);
        AssertTrue(first == same, "ComparableValue equality: 42 == 42");
        AssertTrue(first != different, "ComparableValue inequality: 42 != 99");

        var low = new ComparableValue(5);
        var high = new ComparableValue(10);
        AssertTrue(low < high, "ComparableValue ordering: 5 < 10");
        AssertFalse(high < low, "ComparableValue ordering: 10 < 5 is false");
        AssertTrue(high > low, "ComparableValue ordering: 10 > 5");
        AssertFalse(low > high, "ComparableValue ordering: 5 > 10 is false");
    }

    public void TestBitwiseAnd()
    {
        var left = new BitwiseValue(0b1100);
        var right = new BitwiseValue(0b1010);
        AssertEqual(0b1000u, (left & right).Value, "BitwiseValue AND: overlapping bits");
        AssertEqual(0b1110u, (left | right).Value, "BitwiseValue OR: all set bits");
        AssertEqual(0b0110u, (left ^ right).Value, "BitwiseValue XOR: differing bits");
    }

    public void TestUnaryNot()
    {
        AssertFalse(!new UnaryValue(true, 0), "UnaryValue logical inversion: true becomes false");
        AssertTrue(!new UnaryValue(false, 0), "UnaryValue logical inversion: false becomes true");

        var bits = new UnaryValue(false, 0x0000FF00);
        AssertEqual(0xFFFF00FFu, (~bits).IntValue, "UnaryValue bitwise complement: all 32 bits invert");
    }
}
