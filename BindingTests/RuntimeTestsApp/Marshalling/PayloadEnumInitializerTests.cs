// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System;
using System.Linq;
using System.Reflection;
using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Marshalling;

/// <summary>
/// An enum with payload cases that declares its own initializers. Enum initializers have no
/// constructor path yet, so the binding reports each as skipped instead of counting it as bound;
/// what a consumer gets is the case factories, which must keep working beside them. These tests
/// pin that: the factories build every case, and no public constructor or initializer-named
/// factory appears in place of an initializer. Fixture: Enums/PayloadEnumInitializers.swift.
/// </summary>
public class PayloadEnumInitializerTests : TestBase
{
    public PayloadEnumInitializerTests(TestResults results) : base(results) { }

    public void TestTheCaseFactoriesBuildEveryCase()
    {
        using var tagged = PayloadInitEvent.Tagged("door");
        AssertEqual("tagged:door", Functions.PayloadInitEventSummary(tagged), "Tagged factory");
        AssertEqual("tagged:door", tagged.Summary, "Summary on the Tagged case");
        using var count = PayloadInitEvent.Count(3);
        AssertEqual("count:3", Functions.PayloadInitEventSummary(count), "Count factory");
        AssertEqual("empty", Functions.PayloadInitEventSummary(PayloadInitEvent.Empty), "Empty constant");
    }

    public void TestNoInitializerIsPublishedInPlaceOfOne()
    {
        var type = typeof(PayloadInitEvent);
        AssertEqual(0, type.GetConstructors(BindingFlags.Public | BindingFlags.Instance).Length, "no public constructor");
        var factories = type.GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Where(m => m.ReturnType == type && !m.IsSpecialName)
            .Select(m => m.Name)
            .Distinct()
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToArray();
        AssertEqual("Count,Tagged", string.Join(",", factories), "the only factories are the case factories");
    }
}
