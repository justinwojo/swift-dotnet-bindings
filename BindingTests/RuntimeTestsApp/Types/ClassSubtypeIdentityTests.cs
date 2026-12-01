// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Types;

/// <summary>
/// A class-typed return or callback argument is declared with a base class while the Swift instance
/// behind it is often a subclass. The binding must hand C# the instance's most-derived bound wrapper
/// (so <c>is Derived</c> holds and the derived members are reachable), fall back to the nearest bound
/// ancestor for a subclass it never saw, and hand back the caller's own object when that object, built
/// from a C# subclass of a generated wrapper, is what Swift returns.
/// </summary>
public class ClassSubtypeIdentityTests : TestBase
{
    public ClassSubtypeIdentityTests(TestResults results) : base(results) { }

    private sealed class ManagedShape : SubtypeShape
    {
        public ManagedShape(int tag) : base("managed") { Tag = tag; }
        public int Tag { get; }
    }

    private sealed class ManagedCircle : SubtypeCircle
    {
        public ManagedCircle(int radius) : base(radius) { }
        public string Note { get; set; } = "";
    }

    private sealed class RecordingObserver : ISubtypeShapeObserver
    {
        public SubtypeShape? Seen { get; private set; }

        public string Observe(SubtypeShape shape)
        {
            Seen = shape;
            return shape.GetType().Name;
        }
    }

    // --- Swift-created subtype through a base-typed signature ---

    public void TestBaseTypedReturnArrivesAsDerived()
    {
        using var shape = SubtypeShapeFactory.MakeCircle(5);
        AssertEqual(typeof(SubtypeCircle), shape.GetType(), "a SubtypeCircle returned as SubtypeShape must arrive as the SubtypeCircle wrapper");
        AssertEqual(5, ((SubtypeCircle)shape).Radius, "the derived wrapper must read the instance's own stored property");
        AssertEqual("circle", shape.GetKind(), "the instance must still dispatch to its Swift override");
    }

    public void TestThirdLevelArrivesAsMostDerived()
    {
        using var viaRoot = SubtypeShapeFactory.MakeUnitCircle();
        AssertEqual(typeof(SubtypeUnitCircle), viaRoot.GetType(), "a third-level instance returned as the root must arrive as the third-level wrapper");

        using var viaMiddle = SubtypeShapeFactory.MakeUnitCircleAsCircle();
        AssertEqual(typeof(SubtypeUnitCircle), viaMiddle.GetType(), "a third-level instance returned as the middle class must arrive as the third-level wrapper");
        AssertEqual(1, viaMiddle.Radius, "the inherited stored property must read through the most-derived wrapper");
    }

    public void TestSiblingSubtypeIsNotConfused()
    {
        using var shape = SubtypeShapeFactory.MakeSquare(4);
        AssertEqual(typeof(SubtypeSquare), shape.GetType(), "a SubtypeSquare must arrive as SubtypeSquare");
        AssertFalse(shape is SubtypeCircle, "a sibling subclass must not resolve to SubtypeCircle");
        AssertEqual(4, ((SubtypeSquare)shape).Side, "the sibling wrapper must read its own stored property");
    }

    public void TestUnboundSubclassArrivesAsNearestBoundAncestor()
    {
        using var shape = SubtypeShapeFactory.MakeHidden();
        AssertEqual(typeof(SubtypeCircle), shape.GetType(), "a subclass the binding never saw must arrive as its nearest bound ancestor");
        AssertEqual(7, ((SubtypeCircle)shape).Radius, "the ancestor wrapper must read the inherited stored property");
        AssertEqual("hidden-circle", shape.GetKind(), "the instance must still dispatch to the unbound subclass's override");
    }

    public void TestDeclaredTypeInstanceStaysDeclared()
    {
        using var shape = SubtypeShapeFactory.MakePlain();
        AssertEqual(typeof(SubtypeShape), shape.GetType(), "an instance of the declared class itself must arrive as the declared wrapper");
        AssertEqual("plain", shape.Name, "the declared wrapper must read the instance");
    }

    public void TestOptionalReturnArrivesAsDerived()
    {
        using var present = SubtypeShapeFactory.MakeMaybe(true);
        AssertNotNull(present, "a present Optional<SubtypeShape> must not read as nil");
        AssertEqual(typeof(SubtypeSquare), present!.GetType(), "an Optional<SubtypeShape> holding a SubtypeSquare must arrive as SubtypeSquare");
        AssertNull(SubtypeShapeFactory.MakeMaybe(false), "a nil Optional<SubtypeShape> must still read as null");
    }

    public void TestPropertyAndArrayReturnsArriveAsDerived()
    {
        using var circle = new SubtypeCircle(radius: 9);
        using var box = new SubtypeShapeBox(circle);

        using var current = box.Current;
        AssertEqual(typeof(SubtypeCircle), current.GetType(), "a base-typed property getter must return the most-derived wrapper");

        box.Maybe = SubtypeShapeFactory.MakeUnitCircle();
        using var maybe = box.Maybe;
        AssertEqual(typeof(SubtypeUnitCircle), maybe!.GetType(), "an optional base-typed property getter must return the most-derived wrapper");

        var all = box.GetAll();
        AssertEqual(2, all.Count, "the array must keep both elements");
        AssertEqual(typeof(SubtypeCircle), all[0].GetType(), "a base-typed array element holding a SubtypeCircle must arrive as SubtypeCircle");
        AssertEqual(typeof(SubtypeSquare), all[1].GetType(), "a base-typed array element holding a SubtypeSquare must arrive as SubtypeSquare");
        foreach (var element in all)
            element.Dispose();
    }

    public void TestClosureCallbackArgumentArrivesAsDerived()
    {
        using var circle = new SubtypeCircle(radius: 6);
        using var box = new SubtypeShapeBox(circle);

        var seen = box.Visit(shape => shape is SubtypeCircle c ? $"circle:{c.Radius}" : shape.GetType().Name);
        AssertEqual("circle:6", seen, "a closure parameter declared SubtypeShape must receive the SubtypeCircle wrapper");
    }

    public void TestProtocolCallbackArgumentArrivesAsDerived()
    {
        using var square = SubtypeShapeFactory.MakeSquare(8);
        using var box = new SubtypeShapeBox(square);
        var observer = new RecordingObserver();

        var seen = box.Notify(observer);
        AssertEqual(nameof(SubtypeSquare), seen, "a protocol requirement's SubtypeShape parameter must receive the SubtypeSquare wrapper");
    }

    public void TestNestedCallbackArgumentArrivesAsDerivedAndOwnsItsReference()
    {
        // The handler receives the instance unretained and also takes a continuation. The wrapper it
        // gets must hold its own reference: disposing it on every call must leave the instance alive.
        using var circle = SubtypeShapeFactory.MakeCircle(2);
        using var box = new SubtypeShapeBox(circle);

        var arrivedAsCircle = 0;
        for (var i = 0; i < 4; i++)
        {
            box.VisitNested((shape, done) =>
            {
                if (shape is SubtypeCircle)
                    arrivedAsCircle++;
                shape.Dispose();
                done();
            });
        }

        AssertEqual(4, arrivedAsCircle, "a nested-callback parameter declared SubtypeShape must receive the SubtypeCircle wrapper");
        AssertEqual(2, ((SubtypeCircle)circle).Radius, "disposing the callback's wrappers must not release the caller's reference");
        using var current = box.Current;
        AssertEqual(2, ((SubtypeCircle)current).Radius, "disposing the callback's wrappers must not release the box's reference");
    }

    // --- Managed subclass identity ---

    public void TestManagedSubclassReturnsAsSameObject()
    {
        using var mine = new ManagedShape(tag: 42);
        using var box = new SubtypeShapeBox(mine);

        var echoed = box.Echo(mine);
        AssertTrue(ReferenceEquals(mine, echoed), "a C# subclass instance passed to Swift and returned must come back as the same object");
        AssertTrue(ReferenceEquals(mine, box.EchoOptional(mine)), "the same through an Optional return");
        AssertTrue(ReferenceEquals(mine, box.Current), "the same through a stored property");
        AssertEqual(42, ((ManagedShape)box.Current).Tag, "the returned object must carry the caller's managed state");

        box.Maybe = mine;
        AssertTrue(ReferenceEquals(mine, box.Maybe), "the same through an Optional stored property");
    }

    public void TestManagedSubclassArrivesAsSameObjectInCallbacks()
    {
        using var mine = new ManagedShape(tag: 7);
        using var box = new SubtypeShapeBox(mine);

        SubtypeShape? fromClosure = null;
        box.Visit(shape => { fromClosure = shape; return ""; });
        AssertTrue(ReferenceEquals(mine, fromClosure), "a closure parameter must receive the caller's own object");

        var observer = new RecordingObserver();
        box.Notify(observer);
        AssertTrue(ReferenceEquals(mine, observer.Seen), "a protocol requirement's parameter must receive the caller's own object");

        // The nested-callback reader hands back the peer too, and handing it back must not cost the
        // instance a reference: after several calls the object and the box still read it.
        var allSame = true;
        for (var i = 0; i < 4; i++)
            box.VisitNested((shape, done) => { allSame &= ReferenceEquals(mine, shape); done(); });
        AssertTrue(allSame, "a nested-callback parameter must receive the caller's own object");
        AssertEqual("managed", mine.Name, "the caller's object must still own a live instance");
        AssertTrue(ReferenceEquals(mine, box.Current), "the box must still hold the same instance");
    }

    public void TestManagedSubclassOfBoundDerivedReturnsAsSameObject()
    {
        using var mine = new ManagedCircle(radius: 3) { Note = "kept" };
        using var box = new SubtypeShapeBox(mine);

        var echoed = box.Echo(mine);
        AssertTrue(ReferenceEquals(mine, echoed), "a C# subclass of a bound derived class must come back as the same object");
        AssertEqual("kept", ((ManagedCircle)echoed).Note, "the returned object must carry the caller's managed state");

        // A Swift-created instance of the same bound class is not the caller's object.
        using var fresh = SubtypeShapeFactory.MakeCircle(3);
        AssertEqual(typeof(SubtypeCircle), fresh.GetType(), "a Swift-created SubtypeCircle must not resolve to a managed subclass");
    }

    public void TestDisposedManagedSubclassIsNotReturned()
    {
        var mine = new ManagedShape(tag: 1);
        using var box = new SubtypeShapeBox(mine);
        mine.Dispose();

        // Swift still holds the instance; the caller's object no longer owns it.
        using var current = box.Current;
        AssertFalse(ReferenceEquals(mine, current), "a disposed managed object must not be handed back");
        AssertEqual(typeof(SubtypeShape), current.GetType(), "the instance must arrive as its bound class once its managed object is disposed");
        AssertEqual("managed", current.Name, "the fresh wrapper must read the live instance");
    }

    public void TestGeneratedTypeInstanceIsNotIdentityMapped()
    {
        // Only C# subclass instances are identity-mapped. An instance of the generated type keeps
        // its one-wrapper-per-crossing behaviour, so disposing a returned wrapper never disposes the
        // caller's own.
        using var shape = new SubtypeShape(name: "own");
        using var box = new SubtypeShapeBox(shape);

        using var echoed = box.Echo(shape);
        AssertFalse(ReferenceEquals(shape, echoed), "a generated-type instance must still return as a new wrapper");
        AssertEqual(typeof(SubtypeShape), echoed.GetType(), "the new wrapper must be of the instance's class");
        echoed.Dispose();
        AssertEqual("own", shape.Name, "disposing the returned wrapper must leave the caller's wrapper usable");
    }

    // --- NSObject-rooted hierarchy ---

    public void TestNSObjectRootedReturnArrivesAsDerived()
    {
        using var action = SubtypeNSActionFactory.MakeMute(true);
        AssertTrue(action is SubtypeNSMuteAction, "an NSObject-rooted subclass returned as its root must arrive as the subclass wrapper");
        AssertTrue(((SubtypeNSMuteAction)action).Muted, "the derived wrapper must read the instance's own stored property");
        AssertEqual("mute", action.Label, "the inherited stored property must read through the derived wrapper");

        using var plain = SubtypeNSActionFactory.MakePlain();
        AssertEqual(typeof(SubtypeNSAction), plain.GetType(), "an instance of the NSObject-rooted root itself must arrive as the root");
    }

    public void TestNSObjectRootedCallbackArgumentArrivesAsDerived()
    {
        // Created on the Swift side, so there is no existing peer to find: the wrapper type must come
        // from the instance's class.
        var seen = SubtypeNSActionFactory.PerformOnFresh(a => a is SubtypeNSMuteAction m ? $"mute:{m.Muted}" : a.GetType().Name);
        AssertEqual("mute:True", seen, "a closure parameter declared with the NSObject-rooted root must receive the subclass wrapper");
    }

    public void TestNSObjectRootedCallbackArgumentKeepsItsPeer()
    {
        using var action = new SubtypeNSMuteAction(muted: false);
        SubtypeNSAction? seen = null;
        SubtypeNSActionFactory.Perform(action, a => { seen = a; return ""; });
        AssertTrue(ReferenceEquals(action, seen), "a closure parameter must receive the caller's existing NSObject-rooted peer");
    }

    public void TestNSObjectRootedInstanceReturnsAsSameObject()
    {
        using var action = new SubtypeNSMuteAction(muted: true);
        var echoed = SubtypeNSActionFactory.Echo(action);
        AssertTrue(ReferenceEquals(action, echoed), "an NSObject-rooted instance passed to Swift and returned must come back as its existing peer");
    }
}
