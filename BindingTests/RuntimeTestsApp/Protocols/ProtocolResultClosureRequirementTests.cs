// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Protocols;

#pragma warning disable SB0010 // the interface is consumed forward only; nothing here implements it for Swift to call back

/// <summary>
/// Protocol requirements taking a <c>(Result&lt;T, any Error&gt;) -> Void</c> closure, called through
/// the interface. The interface declaration and the conformer's member are spelled by different
/// translators; the binding compiling is the first gate (a disagreement is CS0535), and the calls
/// through the interface reference prove the member the interface declares is the one the class
/// implements and marshals.
/// </summary>
public class ProtocolResultClosureRequirementTests : TestBase
{
    public ProtocolResultClosureRequirementTests(TestResults results) : base(results) { }

#pragma warning disable SB0003 // a concrete conformer: the interface call reaches its own implementation; SB0003 concerns Swift-vended values
    public void TestClassPayloadSuccessThroughInterface()
    {
        {
            using var owner = new ResultCallbackFileSource(shouldFail: false);
            IResultCallbackSource source = owner;
            int calls = 0;
            string? label = null;
            int magnitude = -1;

            source.Load(result =>
            {
                calls++;
                using (result)
                {
                    if (result.IsSuccess)
                    {
                        using var payload = result.Success;
                        label = payload.Label;
                        magnitude = payload.Magnitude;
                    }
                }
            });

            AssertEqual(1, calls, "Class result success: exactly one callback");
            AssertEqual("loaded", label, "Class result success: label");
            AssertEqual(42, magnitude, "Class result success: magnitude");
        }

        {
            using var owner = new ResultCallbackFileSource(shouldFail: true);
            IResultCallbackSource source = owner;
            int calls = 0;
            bool sawFailure = false;

            source.Load(result =>
            {
                calls++;
                using (result)
                    sawFailure = result.IsFailure;
            });

            AssertEqual(1, calls, "Class result failure: exactly one callback");
            AssertTrue(sawFailure, "Class result failure: error arm reaches the closure");
        }
    }

    public void TestDataSuccessThroughInterface()
    {
        {
            using var owner = new ResultCallbackFileSource(shouldFail: false);
            IResultCallbackSource source = owner;
            int calls = 0;
            byte[]? bytes = null;

            source.LoadData(result =>
            {
                calls++;
                using (result)
                {
                    if (result.IsSuccess)
                        bytes = result.Success.ToByteArray();
                }
            });

            AssertEqual(1, calls, "Data result success: exactly one callback");
            AssertTrue(bytes != null && bytes.Length == 4, "Data result success: four-byte payload");
            AssertEqual((byte)1, bytes![0], "Data result success: first byte");
            AssertEqual((byte)4, bytes[3], "Data result success: last byte");
        }

        {
            using var owner = new ResultCallbackFileSource(shouldFail: true);
            IResultCallbackSource source = owner;
            int calls = 0;
            bool sawFailure = false;

            source.LoadData(result =>
            {
                calls++;
                using (result)
                    sawFailure = result.IsFailure;
            });

            AssertEqual(1, calls, "Data result failure: exactly one callback");
            AssertTrue(sawFailure, "Data result failure: error arm reaches the closure");
        }
    }
#pragma warning restore SB0003
}
