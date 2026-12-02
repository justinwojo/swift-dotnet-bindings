// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Async;

/// <summary>
/// Reading an actor's isolated property from C#. Swift requires an <c>await</c> for the read, so the
/// binding exposes each isolated property as a <c>Get{Name}Async</c> method that reads on the actor's
/// executor, as it does the actor's isolated methods. A nonisolated property stays synchronous.
/// </summary>
public class ActorIsolatedPropertyTests : TestBase
{
    public ActorIsolatedPropertyTests(TestResults results) : base(results) { }

    public async Task TestIsolatedPropertiesReadThroughTheActor()
    {
        using var stepper = Functions.MakeActorStepper(5);
        AssertEqual(0, await WithTimeout(stepper.GetStepCountAsync(), DefaultAsyncTimeout), "stored var starts at zero");
        AssertEqual(5, await WithTimeout(stepper.GetLimitAsync(), DefaultAsyncTimeout), "stored let reads through the actor");

        AssertEqual(3, await WithTimeout(stepper.AdvanceAsync(3), DefaultAsyncTimeout), "advance returns the new count");
        AssertEqual(3, await WithTimeout(stepper.GetStepCountAsync(), DefaultAsyncTimeout), "the read observes the actor's writes");
        AssertEqual("step 3 of 5", await WithTimeout(stepper.GetStepLabelAsync(), DefaultAsyncTimeout), "computed property reads through the actor");
        AssertEqual("ActorStepper", stepper.Kind, "the nonisolated property stays a synchronous property");
    }

    public async Task TestReadsInterleavedWithWritesSeeWholeValues()
    {
        // Reads race the actor's own writes; each read must run on the actor's executor and see a
        // count the actor actually held, never a torn or out-of-range value.
        using var stepper = Functions.MakeActorStepper(1000);
        var writer = stepper.AdvanceAsync(200);
        var last = 0;
        for (var i = 0; i < 50; i++)
        {
            var seen = await WithTimeout(stepper.GetStepCountAsync(), DefaultAsyncTimeout);
            AssertTrue(seen >= last && seen <= 200, $"read {i} saw {seen} after {last}");
            last = seen;
        }
        AssertEqual(200, await WithTimeout(writer, DefaultAsyncTimeout), "the writer finishes");
        AssertEqual(200, await WithTimeout(stepper.GetStepCountAsync(), DefaultAsyncTimeout), "final count");
    }
}
