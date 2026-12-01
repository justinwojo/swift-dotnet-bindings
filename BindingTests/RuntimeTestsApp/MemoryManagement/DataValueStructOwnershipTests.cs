// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.MemoryManagement;

/// <summary>
/// A @frozen struct whose stored property is a Data (MemoryManagement/DataValueStructOwnership.swift)
/// holds a +1 on the Data's out-of-line storage. Whatever the struct projects to, the managed
/// value a call hands back owns that +1, and disposing it must release it. The fixture's payload
/// storage records into the lifetime counters, so an unreleased +1 shows as a live count that
/// never returns to zero.
/// </summary>
public class DataValueStructOwnershipTests : TestBase
{
    public DataValueStructOwnershipTests(TestResults results) : base(results) { }

    private const int Iterations = 50;

    private static void DrainFinalizers()
    {
        for (int i = 0; i < 4; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
        GC.Collect();
    }

    public void TestReturnedEnvelope_DisposeReleasesItsPayload()
    {
        DrainFinalizers();
        LifetimeTracker.Reset();

        LifetimeTracker.RunIsolated(() =>
        {
            for (int i = 0; i < Iterations; i++)
            {
                using var envelope = TrackedDataEnvelope.Make(7);
                AssertEqual(4096, (int)envelope.Length, "Make(tag:): payload length");
                AssertEqual(7, (int)envelope.FirstByte, "Make(tag:): payload contents");
            }
        });
        DrainFinalizers();

        LifetimeTracker.AssertNoLeaks("a returned envelope's Data payload must be released once the envelope is disposed");
    }

    public void TestPropertyEnvelope_DisposeReleasesItsPayload()
    {
        DrainFinalizers();
        LifetimeTracker.Reset();

        LifetimeTracker.RunIsolated(() =>
        {
            for (int i = 0; i < Iterations; i++)
            {
                using var holder = new TrackedDataEnvelopeHolder(9);
                using var envelope = holder.Envelope;
                AssertEqual(4096, (int)envelope.Length, "holder.envelope: payload length");
                AssertEqual(9, (int)envelope.FirstByte, "holder.envelope: payload contents");
            }
        });
        DrainFinalizers();

        LifetimeTracker.AssertNoLeaks("an envelope read through a property must release its copy's Data payload once disposed");
    }
}
