// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Generics;

/// <summary>
/// Concrete specializations over standard-library scalars the module extends to its own protocol
/// (<c>CsmStdlibConformers.swift</c>): <c>extension Int: CsmStdlibMeasurable</c> and the
/// <c>Double</c>, <c>Bool</c> and <c>String</c> ones specialize like the module's own conformer,
/// Swift computes each measure from the value the C# caller passed, and a generic result closed
/// over each comes back as the value Swift returned.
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

    public void TestStringConformer_PassesTheText()
    {
        using var meter = new CsmStdlibMeter();
        AssertEqual(100 + 3 * 6, meter.Measure("h\u00e9llo"), "measure(_:) over a String of 6 UTF-8 bytes");
        AssertEqual(100, meter.Measure(""), "measure(_:) over an empty String");
        AssertEqual(100 + 3 * 3, meter.Measure("a\0b"), "measure(_:) over a String holding a NUL");
        AssertEqual("measure=6", CsmStdlibMeter.Describe("ab"), "static describe(_:) over String");
    }

    public void TestBoolConformer_PassesTheFlag()
    {
        using var meter = new CsmStdlibMeter();
        AssertEqual(107, meter.Measure(true), "measure(_:) over true");
        AssertEqual(101, meter.Measure(false), "measure(_:) over false");
        AssertEqual("measure=7", CsmStdlibMeter.Describe(true), "static describe(_:) over Bool");
    }

    public void TestGenericResult_ComesBackAsEachConformer()
    {
        using var meter = new CsmStdlibMeter();
        AssertEqual((nint)(-42), meter.Echo((nint)(-42)), "echo(_:) over Int");
        AssertEqual(nint.MaxValue, meter.Echo(nint.MaxValue), "echo(_:) over Int's largest value");
        AssertEqual(2.5, meter.Echo(2.5), "echo(_:) over Double");
        AssertEqual(true, meter.Echo(true), "echo(_:) over true");
        AssertEqual(false, meter.Echo(false), "echo(_:) over false");
        AssertEqual("h\u00e9llo", meter.Echo("h\u00e9llo"), "echo(_:) over a String");
        AssertEqual("", meter.Echo(""), "echo(_:) over an empty String");
        using var own = new CsmStdlibOwnMeasurable(raw: 3);
        using var back = meter.Echo(own);
        AssertEqual(3, back.Raw, "echo(_:) over the module's own conformer");
    }

    public void TestModuleConformer_StillSpecializes()
    {
        using var meter = new CsmStdlibMeter();
        using var own = new CsmStdlibOwnMeasurable(raw: 3);
        AssertEqual(115, meter.Measure(own), "measure(_:) over the module's own conformer");
        AssertEqual("measure=15", CsmStdlibMeter.Describe(own), "static describe(_:) over the module's own conformer");
    }
}
