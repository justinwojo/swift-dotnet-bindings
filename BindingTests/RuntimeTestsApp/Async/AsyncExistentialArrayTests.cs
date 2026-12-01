// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System.Reflection;
using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;
using SwiftBindingsTestLib.SwiftInterop;

namespace RuntimeTestsApp.Async;

/// <summary>
/// Regression gate for Issue #34: SB0001 must NOT fire on async methods whose
/// parameter is an existential array (<c>[any Proto]</c>). Those shapes round-trip
/// cleanly through the async wrapper path — the C# P/Invoke surface is uniformly
/// blittable because <c>HasNonBlittablePInvokeTypes</c> early-returns <c>false</c>
/// for async methods. The matching sync-with-closure shape now takes the typed-address
/// collection adapter and must remain callable without SB0001.
/// </summary>
public class AsyncExistentialArrayTests : TestBase
{
    public AsyncExistentialArrayTests(TestResults results) : base(results) { }

    private static bool HasSb0001Obsolete(MethodInfo method)
    {
        foreach (var attr in method.GetCustomAttributes<ObsoleteAttribute>(inherit: false))
        {
            if (attr.DiagnosticId == "SB0001")
                return true;
        }
        return false;
    }

    public async Task TestWorkingAsyncShape_RoundTrips()
    {
        var client = new GenerateContentClient();
        var parts = new IPartsRepresentable[]
        {
            new TextPart("alpha"),
            new TextPart("beta"),
        };
        var result = await WithTimeout(client.GenerateContentAsync(parts), DefaultAsyncTimeout);
        AssertEqual("alpha,beta", result, "GenerateContentAsync joins the two populated labels in order");

        var empty = await WithTimeout(
            client.GenerateContentAsync(Array.Empty<IPartsRepresentable>()),
            DefaultAsyncTimeout);
        AssertEqual("", empty, "GenerateContentAsync joins an empty array to an empty string");
    }

    public async Task TestWorkingAsyncFreeFunction_RoundTrips()
    {
        var parts = new IPartsRepresentable[]
        {
            new TextPart("a"),
            new TextPart("b"),
            new TextPart("c"),
        };
        var count = await WithTimeout(SwiftBindingsTestLib.Functions.GenerateContentFreeAsync(parts), DefaultAsyncTimeout);
        AssertEqual(3, count, "GenerateContentFreeAsync should return the parts count");
    }

    public void TestWorkingAsyncShape_NotMarkedSb0001()
    {
        var method = typeof(GenerateContentClient).GetMethod(
            nameof(GenerateContentClient.GenerateContentAsync),
            BindingFlags.Public | BindingFlags.Instance);
        AssertNotNull(method, "GenerateContentAsync method should exist on GenerateContentClient");
        AssertFalse(HasSb0001Obsolete(method!),
            "GenerateContentAsync([any Proto]) must NOT be flagged SB0001 — the async wrapper surface is uniformly blittable.");
    }

    public void TestWorkingAsyncFreeFunction_NotMarkedSb0001()
    {
        var method = typeof(SwiftBindingsTestLib.Functions).GetMethod(
            nameof(SwiftBindingsTestLib.Functions.GenerateContentFreeAsync),
            BindingFlags.Public | BindingFlags.Static);
        AssertNotNull(method, "GenerateContentFreeAsync should exist as a free function");
        AssertFalse(HasSb0001Obsolete(method!),
            "generateContentFreeAsync(parts:) must NOT be flagged SB0001 — free-function async shape is equally safe.");
    }

    public void TestStreamShape_RoundTripsBothExistentialArrayEdges()
    {
        using var client = new GenerateContentClient();
        var parts = new IPartsRepresentable[]
        {
            new TextPart("first"),
            new TextPart("second"),
        };
        int calls = 0;
        var labels = new List<string>();

        client.GenerateContentStream(parts, containers =>
        {
            calls++;
            foreach (var container in containers)
            {
                using var part = new PartsRepresentableProxy(container);
                labels.Add(part.Label);
            }
        });

        AssertEqual(1, calls, "GenerateContentStream's populated input invokes the callback once");
        AssertEqual(2, labels.Count, "GenerateContentStream's populated callback array keeps both labels");
        AssertEqual("first", labels[0], "GenerateContentStream's populated callback preserves the first label");
        AssertEqual("second", labels[1], "GenerateContentStream's populated callback preserves the second label");

        int emptyCount = -1;
        client.GenerateContentStream(Array.Empty<IPartsRepresentable>(), values => emptyCount = values.Count);
        AssertEqual(0, emptyCount, "GenerateContentStream's empty input yields an empty callback array");
    }

    public void TestStreamShape_NotMarkedSb0001()
    {
        var method = typeof(GenerateContentClient).GetMethod(
            nameof(GenerateContentClient.GenerateContentStream),
            BindingFlags.Public | BindingFlags.Instance);
        AssertNotNull(method, "GenerateContentStream should exist on GenerateContentClient");
        AssertFalse(HasSb0001Obsolete(method!),
            "GenerateContentStream(parts:onChunk:) uses a Cdecl outer wrapper and typed-address callback adapter.");
    }
}
