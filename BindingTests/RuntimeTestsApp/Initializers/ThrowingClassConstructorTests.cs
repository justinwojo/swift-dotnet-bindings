// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using Swift.Runtime;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Initializers;

/// <summary>
/// A throwing CLASS constructor places the swifterror-out pointer in the FIRST integer
/// register, AHEAD of the value arguments — so on the cdecl side <c>lo</c>/<c>hi</c> shift up one
/// register. The thunk must capture the error-out from the leading register and shift the value
/// arguments back down for swiftcc. The earlier bug read the error pointer as the first value
/// argument (and never captured swifterror): on the success path it corrupted <c>lo</c>/<c>hi</c>,
/// and on the failure path it dropped the thrown error entirely.
///
/// <see cref="ValidatedConfig"/> in <see cref="InitializerTests"/> covers a throwing STRUCT init
/// (indirect-return self, different register layout). <c>RangeBox</c> is the distinct class shape
/// where the error-out leads two by-value arguments. Both the value round-trip (success) and the
/// error description (failure) are asserted, because each catches a different half of the bug.
/// </summary>
public class ThrowingClassConstructorTests : TestBase
{
    public ThrowingClassConstructorTests(TestResults results) : base(results) { }

    public void TestRangeBoxValidConstructionPreservesArgs()
    {
        foreach (var (lo, hi) in new[] { (3, 11), (5, 5) })
        {
            using var box = new RangeBox(lo, hi);
            AssertEqual(lo, box.Lo, $"RangeBox({lo}, {hi}): lo after the error-register shift");
            AssertEqual(hi, box.Hi, $"RangeBox({lo}, {hi}): hi after the error-register shift");
            AssertEqual(hi - lo, box.GetSpan(), $"RangeBox({lo}, {hi}): span");
        }
    }

    public void TestRangeBoxInvalidRangeThrowsAndCapturesError()
    {
        // Failure path: lo > hi throws BoundsError.invalidRange. The thrown error must reach C# — the
        // earlier bug dropped it because swifterror was never captured from the leading register.
        SwiftException? caught = null;
        try
        {
            using var box = new RangeBox(11, 3);
        }
        catch (SwiftException ex)
        {
            caught = ex;
        }

        AssertNotNull(caught, "RangeBox(11, 3) must throw because lo > hi");
        AssertTrue(caught!.Message.Contains("invalidRange"),
            $"thrown BoundsError.invalidRange must survive the error-leads capture, got: {caught.Message}");
        TestLogger.Info($"RangeBox(11, 3) threw: {caught.Message}");
    }
}
