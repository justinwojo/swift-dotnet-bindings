// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Properties;

/// <summary>
/// Tests property getters and setters on non-frozen structs through generated @_cdecl wrappers.
/// Non-frozen struct property accessors use opaque accessor calling conventions (x8 indirect
/// buffer for getters, [x0] indirect read for setters) that are incompatible with ARM64 thunks.
/// The thunk gate (commit 7edd11a7) rejects these from thunk emission, falling back to @_cdecl.
/// If the thunk gate were reverted, these tests would SIGSEGV on simulator.
///
/// Coverage:
/// - NonFrozenPoint: Double property get/set (blittable)
/// - NonFrozenMutableProps: Int32 property get/set + String property get/set
/// - NonFrozenStructWithProperties: let property get + var property get/set + computed property get
/// </summary>
public class NonFrozenPropertyTests : TestBase
{
    public NonFrozenPropertyTests(TestResults results) : base(results) { }

    #region NonFrozenPoint — Double Properties (get + set)

    public void TestNonFrozenPointPropertyLifecycle()
    {
        using var point = new NonFrozenPoint(x: 3.0, y: 4.0);
        AssertApproxEqual(3.0, point.X, message: "Point construction: initial X");
        AssertApproxEqual(4.0, point.Y, message: "Point construction: initial Y");
        point.X = 10.0;
        AssertApproxEqual(10.0, point.X, message: "Point X write: X changes");
        AssertApproxEqual(4.0, point.Y, message: "Point X write: Y remains intact");
        point.Y = 20.0;
        AssertApproxEqual(20.0, point.Y, message: "Point Y write: Y changes");
        AssertApproxEqual(10.0, point.X, message: "Point Y write: X remains intact");
        point.X = 5.0;
        point.Y = 12.0;
        AssertApproxEqual(5.0, point.X, message: "Point two writes: X");
        AssertApproxEqual(12.0, point.Y, message: "Point two writes: Y");
        AssertApproxEqual(13.0, point.GetDistanceFromOrigin(), message: "Point two writes: Swift reads both fields");
        point.X = 0.0;
        point.Y = 0.0;
        AssertApproxEqual(0.0, point.GetDistanceFromOrigin(), message: "Point zeroed: Swift sees the origin");
    }

    #endregion

    #region NonFrozenMutableProps — Int32 + String Properties (get + set)

    public void TestNonFrozenMutablePropertiesRoundTrip()
    {
        using var props = new NonFrozenMutableProps(value: 42, label: "hello");
        AssertEqual(42, props.Value, "Mutable properties: initial Value");
        AssertEqual("hello", props.Label, "Mutable properties: initial Label");
        props.Value = 99;
        AssertEqual(99, props.Value, "Int32 write: Value changes");
        AssertEqual("hello", props.Label, "Int32 write: Label remains intact");
        props.Label = "changed";
        AssertEqual("changed", props.Label, "String write: Label changes");
        AssertEqual(99, props.Value, "String write: Value remains intact");
    }

    #endregion

    #region NonFrozenStructWithProperties — let/var/computed (mixed accessors)

    public void TestNonFrozenConstantMutableAndComputedProperties()
    {
        using var value = new NonFrozenStructWithProperties(constantValue: 10, mutableValue: 20);
        AssertEqual(10, value.ConstantValue, "Mixed accessors: initial constant");
        AssertEqual(20, value.MutableValue, "Mixed accessors: initial mutable value");
        AssertEqual(40, value.Doubled, "Computed property: initial doubled value");
        value.MutableValue = 50;
        AssertEqual(50, value.MutableValue, "Mutable setter: read-back");
        AssertEqual(10, value.ConstantValue, "Mutable setter: constant remains intact");
        AssertEqual(100, value.Doubled, "Computed property: Swift sees the new mutable value");
    }

    #endregion
}
