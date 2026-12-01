// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#if WORKOUTKIT_SMOKE
using System;
using System.Runtime.Versioning;
using RuntimeTestsApp.Infrastructure;

namespace RuntimeTestsApp.SmokeTests;

/// <summary>
/// Smoke test for the Apple-framework direct-mode pipeline on WorkoutKit.
/// Consumes the externally-built <c>WorkoutKit.Swift.iOS.dll</c> +
/// <c>WorkoutKitSwiftBindings.xcframework</c> from the gitignored in-tree snapshot at
/// <c>BindingTests/obj/WorkoutKitSnapshot/</c> and exercises metadata-only assertions.
///
/// Gated by <c>WORKOUTKIT_SMOKE</c>. Regenerate with
/// <c>nuke regenerate-apple-snapshot --framework WorkoutKit</c>.
///
/// <b>Deliberately excluded:</b> Anything requiring HealthKit authorization or an
/// active workout session. This smoke test is strictly metadata-only.
/// </summary>
public class WorkoutKitSmokeTests : TestBase
{
    public WorkoutKitSmokeTests(TestResults results) : base(results) { }

    [SupportedOSPlatform("ios17.0")]
    public void TestRepresentativeTypesLoad()
    {
        try
        {
            AssertEqual("WorkoutKit.CustomWorkout", typeof(WorkoutKit.CustomWorkout).FullName,
                "WorkoutKit.CustomWorkout resolves from the generated binding");
            AssertEqual("WorkoutKit.WorkoutPlan", typeof(WorkoutKit.WorkoutPlan).FullName,
                "WorkoutKit.WorkoutPlan resolves from the generated binding");
        }
        catch (Exception ex)
        {
            LogExceptionChain(ex);
            throw;
        }
    }

    private static void LogExceptionChain(Exception ex)
    {
        var inner = ex;
        var depth = 0;
        while (inner != null)
        {
            TestLogger.Info($"  [ex{depth}] {inner.GetType().FullName}: {inner.Message}");
            if (inner.StackTrace != null)
                TestLogger.Info($"  [ex{depth}] stack: {inner.StackTrace}");
            inner = inner.InnerException;
            depth++;
        }
    }
}

#endif
