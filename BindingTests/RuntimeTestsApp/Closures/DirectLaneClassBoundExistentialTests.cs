// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System.Linq;
using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Closures;

/// <summary>
/// A class-bound existential in a closure handed to Swift.
///
/// <para>Swift passes <c>any P</c> for a class-bound <c>P</c> to a closure as two registers, the
/// instance and its witness table, <c>(any P)?</c> as the same pair with a zero instance for nil, and
/// returns it in two registers. The direct Swift-convention callback declares the five-word opaque
/// container, which it receives and returns by address, so it has no carrier for the pair and those
/// members are refused (Closures/DirectLaneClassBoundExistential.swift). The <c>@convention(c)</c>
/// adapter hands the pair over behind a pointer of its own and keeps carrying the plain argument.</para>
///
/// <para>The absence assertions are authoritative on the simulator (Mono, no trimming).</para>
/// </summary>
public class DirectLaneClassBoundExistentialTests : TestBase
{
    public DirectLaneClassBoundExistentialTests(TestResults results) : base(results) { }

    public void TestAdapterLaneMethodDeliversTheClassBoundArgument()
    {
        using var host = new DirectLaneBadgeHost();
        int calls = 0;
        int code = -1;

        host.Deliver(41, badge =>
        {
            calls++;
            code = badge.GetCode();
        });

        AssertEqual(1, calls, $"Expected exactly one callback, got {calls}");
        AssertEqual(41, code, $"Expected the badge to answer 41 through its witness table, got {code}");
    }

    public void TestAdapterLaneInitializerDeliversTheClassBoundArgument()
    {
        int calls = 0;
        int code = -1;
        int count = -1;

        using var host = new DirectLaneBadgeHost(badgeCode: 7, completion: (badge, values) =>
        {
            calls++;
            code = badge.GetCode();
            count = values.Count;
        });

        AssertEqual(1, calls, $"Expected exactly one callback, got {calls}");
        AssertEqual(7, code, $"Expected the badge to answer 7 through its witness table, got {code}");
        AssertEqual(1, count, $"Expected the trailing array to carry 1 value, got {count}");
        AssertEqual(7, host.DeliveredCode, $"Expected DeliveredCode 7, got {host.DeliveredCode}");
    }

    public void TestFailableResilientInitializerDeliversTheClassBoundArgument()
    {
        // A failable initializer on a resilient struct takes the constructor wrapper when it has a
        // closure, so the adapter carries the pair and the member is bound.
        int calls = 0;
        int code = -1;

        bool created = DirectLaneBadgeSlip.TryCreate(5, badge =>
        {
            calls++;
            code = badge.GetCode();
        }, out var slip);

        AssertTrue(created, "Expected TryCreate(5) to succeed");
        using (slip)
        {
            AssertEqual(1, calls, $"Expected exactly one callback, got {calls}");
            AssertEqual(5, code, $"Expected the badge to answer 5 through its witness table, got {code}");
            AssertEqual(5, slip.Code, $"Expected Code 5, got {slip.Code}");
        }

        int nilCalls = 0;
        bool nilCreated = DirectLaneBadgeSlip.TryCreate(-1, _ => nilCalls++, out _);
        AssertTrue(!nilCreated, "Expected TryCreate(-1) to report Swift's nil");
        AssertEqual(0, nilCalls, $"Expected no callback for a nil result, got {nilCalls}");
    }

    public void TestDirectLaneClassBoundInitializersAreNotBound()
    {
        var parameterNames = typeof(DirectLaneBadgeHost).GetConstructors()
            .SelectMany(c => c.GetParameters())
            .Select(p => p.Name)
            .ToHashSet();

        AssertTrue(!parameterNames.Contains("optionalBadgeCode"),
            "init(optionalBadgeCode:completion:) must not be bound: its closure takes (any DirectLaneBadge)? on the direct callback");
        AssertTrue(!parameterNames.Contains("makeBadge"),
            "init(makeBadge:) must not be bound: its closure returns any DirectLaneBadge on the direct callback");

        // The adapter-carried sibling is bound, so the checks above read a real surface.
        AssertTrue(parameterNames.Contains("badgeCode"), "init(badgeCode:completion:) must remain bound");
    }

    public void TestNestedFrozenStructInitializerDeliversTheClassBoundArgument()
    {
        // The constructor wrapper carries a nested frozen struct through its pointer carrier, so the
        // adapter carries the closure and the initializer is bound.
        int calls = 0;
        int code = -1;

        // A factory: the `anchor:` sibling has the same C# signature once its `#line` is dropped.
        using var framed = DirectLaneBadgeFramed.CreateWithOriginCompletion(new DirectLaneBadgeFrame.Origin(3, 4), badge =>
        {
            calls++;
            code = badge.GetCode();
        });

        AssertEqual(1, calls, $"Expected exactly one callback, got {calls}");
        AssertEqual(7, code, $"Expected the badge to answer 3 + 4 through its witness table, got {code}");
        AssertEqual(7, framed.Total, $"Expected Total 7, got {framed.Total}");
    }

    public void TestBorrowedNonCopyableInitializerDeliversTheClassBoundArgument()
    {
        // The constructor wrapper borrows a non-copyable value through a pointer, so the adapter
        // carries the closure and the initializer is bound; the caller still owns the resource.
        int calls = 0;
        int code = -1;
        var resource = new UniqueResource(9);

        using (var framed = new DirectLaneBadgeFramed(resource, badge =>
        {
            calls++;
            code = badge.GetCode();
        }))
        {
            AssertEqual(1, calls, $"Expected exactly one callback, got {calls}");
            AssertEqual(9, code, $"Expected the badge to answer 9 through its witness table, got {code}");
            AssertEqual(9, framed.Total, $"Expected Total 9, got {framed.Total}");
        }

        AssertEqual(9, resource.GetInspect(), "the borrowed resource is still the caller's");
        AssertEqual(9, resource.Consume(), "the caller can still consume the borrowed resource");
    }

    public void TestCollectionInitializerBindsWithoutItsUncarriedOptionalClosure()
    {
        // Neither callback carries `((any DirectLaneBadge)?) -> Void`, so the binding strips the
        // optional closure and the wrapper passes nil for it; the initializer itself stays bound.
        using var sink = new DirectLaneBadgeSink(new[] { 1.5, 2.5, 3.5 });

        AssertEqual(3, sink.Count, $"Expected Count 3, got {sink.Count}");
        AssertTrue(!sink.Notified, "Swift received nil for the withheld closure");

        var parameterNames = typeof(DirectLaneBadgeSink).GetConstructors()
            .SelectMany(c => c.GetParameters())
            .Select(p => p.Name)
            .ToHashSet();
        AssertTrue(!parameterNames.Contains("onBadge"), "the withheld closure is not part of the C# constructor");
    }

    public void TestVoidParameterKeepsItsPlaceBesideTheWithheldClosure()
    {
        // The wrapper forwards `()` for the Void parameter and nil for the withheld closure; every
        // other argument must still reach its own parameter.
        using var sink = new DirectLaneBadgeSink(new[] { 1.5, 2.5 }, 3);

        AssertEqual(6, sink.Count, $"Expected Count 2 * 3, got {sink.Count}");
        AssertTrue(!sink.Notified, "Swift received nil for the withheld closure");
    }

    public void TestDebugParameterInitializerDeliversTheClassBoundArgument()
    {
        // A #line parameter does not take the initializer off the constructor wrapper: Swift fills
        // the line in, and the adapter carries the closure. Its (Origin, Action) shape collides with
        // init(origin:completion:), so it binds as a factory.
        int calls = 0;
        int code = -1;

        using var framed = DirectLaneBadgeFramed.CreateWithAnchorCompletionLine(new DirectLaneBadgeFrame.Origin(3, 4), badge =>
        {
            calls++;
            code = badge.GetCode();
        });

        AssertEqual(1, calls, $"Expected exactly one callback, got {calls}");
        AssertEqual(12, code, $"Expected the badge to answer 3 * 4 through its witness table, got {code}");
        AssertEqual(12, framed.Total, $"Expected Total 12, got {framed.Total}");
    }
}
