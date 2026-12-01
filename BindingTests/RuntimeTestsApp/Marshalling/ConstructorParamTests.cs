// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Marshalling;

/// <summary>
/// Exercises Swift constructors that accept existential, optional, enum, callback, and Foundation values.
/// </summary>
public class ConstructorParamTests : TestBase
{
    public ConstructorParamTests(TestResults results) : base(results) { }

    #region DescriptionPrinter — Protocol Existential Constructor Param

    public void TestProtocolExistentialParamConstruction()
    {
        using var item = new SimpleItem(id: "ex-1", label: "Existential test");
        using var printer = new DescriptionPrinter(source: item);
        AssertNotNull(printer, "DescriptionPrinter(SimpleItem): result");
        var text = printer.GetText();
        AssertNotNull(text, "DescriptionPrinter(SimpleItem): Swift description");
        AssertTrue(text.Contains("Existential test"), "DescriptionPrinter(SimpleItem): description includes the item's label");
    }

    #endregion

    #region LinkedNode — Optional<Class> Constructor Param

    public void TestOptionalClassParamNil()
    {
        using var first = new LinkedNode(value: 1, previous: null);
        AssertNotNull(first, "LinkedNode(1, nil): result");
        AssertEqual("1 -> nil", first.GetDescribe(), "LinkedNode(1, nil): description");

        using var animal = new Animal(name: "Rex", sound: "Woof");
        using var second = new LinkedNode(value: 2, previous: animal);
        AssertNotNull(second, "LinkedNode(2, Rex): result");
        AssertEqual("2 -> Rex", second.GetDescribe(), "LinkedNode(2, Rex): description");
    }

    #endregion

    #region ShapeMetrics — Complex Enum Constructor Param

    public void TestComplexEnumParamConstruction()
    {
        using var circle = Shape.Circle(radius: 5.0);
        using var metrics = new ShapeMetrics(shape: circle);
        AssertNotNull(metrics, "ShapeMetrics(Circle): result");
        AssertTrue(metrics.GetSummary().Contains("Circle"), "ShapeMetrics(Circle): summary includes the case");
    }

    #endregion

    #region ValidatedName — Non-Frozen Failable Init

    public void TestFailableInitSuccess()
    {
        // init?(name:) succeeds for a non-empty name; the non-frozen struct projects to a
        // class with a static bool TryCreate(name, out result).
        var ok = ValidatedName.TryCreate("Ada", out var validated);
        AssertTrue(ok, "ValidatedName.TryCreate succeeds for a non-empty name");
        AssertNotNull(validated, "successful TryCreate yields a non-null result");
        AssertEqual("Ada", validated.Name, "Name property round-trips the constructor value");
        AssertTrue(validated.GetDescribe().Contains("Ada"), "describe() includes the validated name");
        validated.Dispose();
        TestLogger.Info("ValidatedName.TryCreate success passed");
    }

    public void TestFailableInitFailure()
    {
        // init?(name:) returns nil for an empty name → TryCreate returns false, result is null.
        var ok = ValidatedName.TryCreate("", out var validated);
        AssertFalse(ok, "ValidatedName.TryCreate fails for an empty name (init? returns nil)");
        AssertNull(validated, "failed TryCreate yields a null result");
        TestLogger.Info("ValidatedName.TryCreate failure passed");
    }

    #endregion

    #region CallbackHolder — Closure Constructor Param

    public void TestClosureConstructorParam()
    {
        var received = 0;
        using var holder = new CallbackHolder(label: "trigger", callback: value => received = value);
        AssertNotNull(holder, "CallbackHolder: result");
        AssertEqual("trigger", holder.GetLabel(), "CallbackHolder: label");
        holder.Trigger(value: 42);
        AssertEqual(42, received, "CallbackHolder.Trigger(42): callback argument");
    }

    #endregion

    #region StringSupplierHolder — Closure-Returning-Struct Constructor Param (BUG-4)

    public void TestClosureReturningStructDynamicValue()
    {
        // BUG-4: the Swift callback must write its String into the indirect result buffer.
        var counter = 0;
        using var holder = new StringSupplierHolder(name: "counter", supplier: () => $"count={++counter}");
        AssertNotNull(holder, "StringSupplierHolder: result");
        AssertEqual("counter", holder.GetName(), "StringSupplierHolder: name");
        AssertEqual("count=1", holder.CallSupplier(), "StringSupplierHolder: first indirect String result");
        AssertEqual("count=2", holder.CallSupplier(), "StringSupplierHolder: second indirect String result");
    }

    #endregion

    #region TimestampedBlob — Foundation.Date and Foundation.Data

    public void TestDataRoundTrip()
    {
        var cases = new[]
        {
            (Name: "nonempty Data", Bytes: new byte[] { 0xDE, 0xAD, 0xBE, 0xEF, 0xCA, 0xFE }),
            (Name: "empty Data", Bytes: Array.Empty<byte>()),
        };
        foreach (var (name, bytes) in cases)
        {
            using var blob = new TimestampedBlob(timestamp: DateTimeOffset.UtcNow, contents: bytes);
            AssertNotNull(blob, $"{name}: TimestampedBlob constructed");
            AssertEqual(bytes.Length, blob.GetContentsSize(), $"{name}: Swift reports the input length");

            var retrieved = blob.Contents;
            AssertNotNull(retrieved, $"{name}: Contents");
            AssertEqual(bytes.Length, retrieved.Length, $"{name}: round-trip length");
            for (int i = 0; i < bytes.Length; i++)
                AssertEqual(bytes[i], retrieved[i], $"{name}: round-trip byte {i}");
        }
    }

    #endregion

    #region DirectionHolder — Tag-Only Enum Constructor Param

    public void TestTagOnlyEnumParamConstruction()
    {
        using var holder = new DirectionHolder(direction: Direction.West, label: "left");
        AssertNotNull(holder, "DirectionHolder(West, left): result");
        AssertEqual(Direction.West, holder.Direction, "DirectionHolder(West, left): direction");
        AssertEqual("left", holder.Label, "DirectionHolder(West, left): label");
        AssertTrue(holder.GetDescribe().Contains("left"), "DirectionHolder(West, left): description includes label");
    }

    #endregion
}
