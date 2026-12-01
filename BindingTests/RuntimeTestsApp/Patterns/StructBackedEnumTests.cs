// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Patterns;

public class StructBackedEnumTests : TestBase
{
    public StructBackedEnumTests(TestResults results) : base(results) { }

    public void TestAllStaticInstancesDistinct()
    {
        var cases = new[]
        {
            (Verb: HttpVerb.Get, RawValue: "GET"),
            (Verb: HttpVerb.Post, RawValue: "POST"),
            (Verb: HttpVerb.Put, RawValue: "PUT"),
            (Verb: HttpVerb.Delete, RawValue: "DELETE"),
            (Verb: HttpVerb.Patch, RawValue: "PATCH"),
        };

        foreach (var (verb, rawValue) in cases)
            AssertEqual(rawValue, verb.RawValue.ToString(), $"HttpVerb raw value for {rawValue}");

        for (int i = 0; i < cases.Length; i++)
        {
            for (int j = i + 1; j < cases.Length; j++)
            {
                AssertTrue(cases[i].Verb != cases[j].Verb,
                    $"Distinct static verbs {cases[i].RawValue} and {cases[j].RawValue}");
            }
        }
    }

    public void TestEqualitySameInstance()
    {
        var get = HttpVerb.Get;
        var otherGet = HttpVerb.Get;
        AssertTrue(get == otherGet, "Equal static verbs GET == GET");
        AssertFalse(get != otherGet, "Equal static verbs GET != GET");

        var post = HttpVerb.Post;
        AssertTrue(get != post, "Different static verbs GET != POST");
        AssertFalse(get == post, "Different static verbs GET == POST");
    }

    public void TestCustomConstruction()
    {
        var options = new HttpVerb("OPTIONS");
        AssertEqual("OPTIONS", options.RawValue.ToString(), "Custom OPTIONS raw value");

        var builtin = HttpVerb.Get;
        var get = new HttpVerb("GET");
        AssertTrue(get == builtin, "Custom GET equals static GET");
        var head = new HttpVerb("HEAD");
        AssertTrue(head != builtin, "Custom HEAD differs from static GET");
    }
}
