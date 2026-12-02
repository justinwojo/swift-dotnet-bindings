// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Generics;

/// <summary>
/// Concrete specializations over standard-library scalars the module extends to its own protocol
/// (<c>CsmStdlibConformers.swift</c>): <c>extension Int: CsmStdlibMeasurable</c> and the
/// <c>Double</c> one specialize like the module's own conformer, and Swift computes each measure
/// from the value the C# caller passed.
/// </summary>
public class CsmStdlibConformersTests : TestBase
{
    public CsmStdlibConformersTests(TestResults results) : base(results) { }

    public void TestIntConformer_PassesTheValue()
    {
        using var meter = new CsmStdlibMeter();
        AssertEqual(100 + 2 * 21, meter.Measure((nint)21), "measure(_:) over Int");
        AssertEqual(100 - 2 * 5, meter.Measure((nint)(-5)), "measure(_:) over a negative Int");
        AssertEqual("measure=84", CsmStdlibMeter.Describe((nint)42), "static describe(_:) over Int");
    }

    public void TestDoubleConformer_PassesTheValue()
    {
        using var meter = new CsmStdlibMeter();
        AssertEqual(110, meter.Measure(2.5), "measure(_:) over Double");
        AssertEqual("measure=1", CsmStdlibMeter.Describe(0.25), "static describe(_:) over Double");
    }

    public void TestModuleConformer_StillSpecializes()
    {
        using var meter = new CsmStdlibMeter();
        using var own = new CsmStdlibOwnMeasurable(raw: 3);
        AssertEqual(115, meter.Measure(own), "measure(_:) over the module's own conformer");
        AssertEqual("measure=15", CsmStdlibMeter.Describe(own), "static describe(_:) over the module's own conformer");
    }
}
