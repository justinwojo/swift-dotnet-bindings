// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using System;
using System.IO;
using System.Linq;
using Xunit;

namespace BindingsGeneration.Tests;

public class JsonlSkipReasonTests
{
    [Fact]
    public void ActualAppWriter_SkipReasonsSurviveParsingAndIdentityProjection()
    {
        const string className = "OwnershipGCStressTests";
        const string token = "skip-reason-roundtrip";
        var expected = new Dictionary<string, string>
        {
            ["TestBundle01_LifetimeStress_EqualsAndGenericEnumExtractor"] = "SafeHandle/refcount lifetime stress requires --lifetime",
            ["TestBundleB_ClosureLifetime_EphemeralRepeatCall"] = "Closure lifetime ephemeral stress requires --lifetime",
            ["TestBundleB_ClosureLifetime_HeapAllocShapeMatrix"] = "Heap-alloc shape matrix requires --lifetime",
            ["TestBundleB_ClosureLifetime_PropertySetterReplace"] = "Property-setter replace requires --lifetime",
            ["TestBundleB_ClosureLifetime_GCPressureDuringCall"] = "GC-pressure-during-call requires --lifetime",
        };
        var path = Path.Combine(Path.GetTempPath(), $"skip-reason-{Guid.NewGuid():N}.jsonl");
        var writer = new RuntimeTestsApp.Infrastructure.TestResults();
        try
        {
            writer.InitializeJsonl(path, token);
            writer.BeginClass(className);
            foreach (var (method, reason) in expected)
                writer.Skip($"{className}.{method}", reason);
            writer.FinalizeJsonl();

            var parsed = JsonlTestResults.Parse(File.ReadAllText(path));
            Assert.Equal(expected.Count, parsed.SkipCount);
            Assert.True(parsed.Done);
            Assert.True(parsed.MatchesRunToken(token));
            var tests = parsed.Tests.ToDictionary(test => test.TestName);
            Assert.Equal(expected.Keys.Order(StringComparer.Ordinal), tests.Keys.Order(StringComparer.Ordinal));
            foreach (var (method, reason) in expected)
            {
                var test = tests[method];
                Assert.Equal((method, className, "skip", (string?)reason),
                    (test.TestName, test.ClassName, test.Status, test.Error));
            }

            var current = parsed.Tests.Select(test => new RuntimeIdentityBaseline.TestRecord(
                test.ClassName, test.TestName, test.Status, test.Error ?? "")).ToArray();
            var projection = RuntimeIdentityBaseline.FromResults(current);
            Assert.Equal(expected.OrderBy(item => item.Key, StringComparer.Ordinal).Select(item => (item.Key, item.Value)),
                projection.Skips.OrderBy(test => test.Method, StringComparer.Ordinal).Select(test => (test.Method, test.Reason)));

            var baseline = new RuntimeIdentityBaseline().WithPlatform("device",
                RuntimeIdentityBaseline.FromResults(expected.Keys.Select(method =>
                    new RuntimeIdentityBaseline.TestRecord(className, method, "skip", "")).ToArray()));
            var (regressions, improvements) = baseline.Compare("device", current);
            Assert.Empty(regressions);
            Assert.Empty(improvements);
        }
        finally
        {
            writer.FinalizeJsonl();
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData("skip", "\"error\":\"legacy\"", "legacy")]
    [InlineData("skip", "\"reason\":\"current\",\"error\":\"legacy\"", "current")]
    [InlineData("skip", "\"reason\":null,\"error\":\"legacy\"", "legacy")]
    [InlineData("skip", "\"reason\":73,\"error\":\"legacy\"", "legacy")]
    [InlineData("skip", "\"reason\":\"\",\"error\":\"legacy\"", "")]
    [InlineData("fail", "\"reason\":\"skip-only\",\"error\":\"failure\"", "failure")]
    [InlineData("fail", "\"reason\":\"skip-only\"", null)]
    public void SkipReasonCompatibility_PreservesLegacyErrorAndFailureMeaning(
        string status, string fields, string? expected)
    {
        var jsonl = $"{{\"class\":\"ExampleTests\",\"test\":\"TestValue\",\"status\":\"{status}\",{fields}}}";
        Assert.Equal(expected, Assert.Single(JsonlTestResults.Parse(jsonl).Tests).Error);
    }
}
