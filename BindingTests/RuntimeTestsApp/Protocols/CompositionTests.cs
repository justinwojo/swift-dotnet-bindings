// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Protocols;

/// <summary>
/// Runtime tests for protocol composition patterns (Composition.swift).
/// Exercises ExistentialContainer2+ (multi-witness-table) existentials
/// through free functions accepting `any P & Q` parameters.
///
/// These patterns had zero runtime coverage prior to this session.
/// </summary>
public class CompositionTests : TestBase
{
    public CompositionTests(TestResults results) : base(results) { }

    public void TestPersonConstruction()
    {
        using var person = new Person(name: "Alice", age: 30);
        AssertEqual("Alice", person.Name, "Person constructed with the given name");
        AssertEqual(30, person.Age, "Person constructed with the given age");
    }

    public void TestDescribePersonAsComposition()
    {
        AssertEqual("Diana is 35", TestLibFunctions.DescribePersonAsComposition("Diana", 35),
            "DescribePersonAsComposition with positive age");
        AssertEqual("Eve is 0", TestLibFunctions.DescribePersonAsComposition("Eve", 0),
            "DescribePersonAsComposition with zero age");
    }

    public void TestMultiConformingValueAdd()
    {
        using var value = new MultiConformingValue(value: 10);
        AssertEqual(15, value.Add(5), "MultiConformingValue.Add(5)");
        AssertEqual(7, value.Subtract(3), "MultiConformingValue.Subtract(3)");
        AssertEqual(40, value.Multiply(4), "MultiConformingValue.Multiply(4)");
        AssertEqual(5, value.Divide(2), "MultiConformingValue.Divide(2)");
        AssertEqual(0, value.Divide(0), "MultiConformingValue.Divide(0)");
    }

    public void TestClassBoundConcreteConstruction()
    {
        // The unsupported class-bound composition still leaves both concrete construction paths usable.
        using var constructed = new ClassBoundConcrete(tag: "alpha", marker: "m1");
        AssertEqual("alpha/m1", constructed.GetMarkerLabel(), "ClassBoundConcrete direct construction");
        using var fromFactory = TestLibFunctions.MakeClassBound(tag: "beta", marker: "m2");
        AssertEqual("beta/m2", fromFactory.GetMarkerLabel(), "ClassBoundConcrete returned by MakeClassBound");
    }
}
