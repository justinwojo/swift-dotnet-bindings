// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using Swift.Runtime;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.ErrorHandling;

/// <summary>
/// Typed throws of an error type introduced after the deployment target. The wrapper's shared
/// extractor for such a type names it, so it has to carry the type's floor; without one the wrapper
/// does not compile and the throwing members are withdrawn. Each member here must be bound and must
/// deliver its typed error with the payload intact, for an error type with its own floor and for one
/// whose floor comes only from its enclosing type.
/// </summary>
[global::System.Runtime.Versioning.SupportedOSPlatform("ios17.0")]
[global::System.Runtime.Versioning.SupportedOSPlatform("maccatalyst17.0")]
[global::System.Runtime.Versioning.SupportedOSPlatform("macos14.0")]
[global::System.Runtime.Versioning.SupportedOSPlatform("tvos17.0")]
public class TypedThrowsAvailabilityFloorTests : TestBase
{
    public TypedThrowsAvailabilityFloorTests(TestResults results) : base(results) { }

    public void TestFlooredErrorTypeArrivesTypedWithItsPayload()
    {
        if (!FlooredTypesExist()) return;
        using var checker = new FlooredTypedChecker();
        AssertEqual(7, checker.Check(7), "a value that passes comes back");

        var rejected = Caught<FlooredTypedError>(() => checker.Check(-4));
        AssertTrue(rejected.Error!.TryGetRejected(out var code), "a negative value throws .rejected");
        AssertEqual(-4, code, "the payload survives the extractor");

        var empty = Caught<FlooredTypedError>(() => checker.Check(0));
        AssertEqual(FlooredTypedError.CaseTag.Empty, empty.Error!.Tag, "zero throws .empty");
    }

    public void TestErrorFlooredOnlyByItsEnclosingTypeArrivesTyped()
    {
        if (!FlooredTypesExist()) return;
        AssertEqual(5, FlooredTypedErrorHost.Admit(5), "a value that passes comes back");

        var denied = Caught<FlooredTypedErrorHost.Failure>(() => FlooredTypedErrorHost.Admit(-9));
        AssertTrue(denied.Error!.TryGetDenied(out var reason), "a negative value throws .denied");
        AssertEqual(-9, reason, "the payload survives the extractor");
    }

    // The attributes above only inform the analyzer; on an older OS the types do not exist.
    private static bool FlooredTypesExist()
    {
        if (OperatingSystem.IsIOSVersionAtLeast(17) || OperatingSystem.IsMacOSVersionAtLeast(14)
            || OperatingSystem.IsTvOSVersionAtLeast(17))
            return true;
        TestLogger.Info("the floored error types need iOS 17 / macOS 14 / tvOS 17; skipping on this OS.");
        return false;
    }

    // The typed exception a call throws, with its payload present.
    private static SwiftException<TError> Caught<TError>(Func<int> call)
    {
        try
        {
            var value = call();
            throw new AssertionException($"expected SwiftException<{typeof(TError).Name}>, got {value}");
        }
        catch (SwiftException<TError> ex) when (ex.Error is not null)
        {
            return ex;
        }
    }
}
