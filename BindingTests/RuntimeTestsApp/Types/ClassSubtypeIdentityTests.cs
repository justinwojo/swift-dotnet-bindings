// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System.Diagnostics.CodeAnalysis;
using System.Reflection;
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

    // --- open versus public members ---
    //
    // Swift lets code outside the module override only an `open` member of an `open` class. The
    // projection is `virtual` exactly there, plus where a subclass in the same module overrides a
    // `public` member (the bound subclass's C# `override` needs the slot, and keeps it unless Swift
    // makes the override or its class `final`). Every other member is non-virtual.

    private const BindingFlags InstancePublic = BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly;

    public void TestOpenMemberIsVirtualAndPublicMemberIsNot()
    {
        AssertSlot(typeof(SubtypeShape), "GetKind", isVirtual: true, isSealed: false, "an open method of an open class");
        AssertSlot(typeof(SubtypeShape), "GetPlainTag", isVirtual: false, isSealed: false, "a public method nobody overrides");
        AssertSlot(typeof(SubtypeShape), "GetSummary", isVirtual: true, isSealed: false, "a public method a same-module subclass overrides");
        AssertSlot(typeof(SubtypeCircle), "GetSummary", isVirtual: true, isSealed: false, "the same-module public override in an open class");
        AssertPropertySlot(typeof(SubtypeShape), "Corners", isVirtual: true, isSealed: false, "an open property");
        AssertPropertySlot(typeof(SubtypeShape), "Detail", isVirtual: true, isSealed: false, "a public property a same-module subclass overrides");
        AssertPropertySlot(typeof(SubtypeShape), "PlainDetail", isVirtual: false, isSealed: false, "a public property nobody overrides");
        AssertPropertySlot(typeof(SubtypeSquare), "Detail", isVirtual: true, isSealed: true, "the same-module public property override in a final class");
        AssertSlot(typeof(SubtypeToken), "GetConstant", isVirtual: false, isSealed: false, "a method of a public (non-open) class nobody overrides");
        AssertSlot(typeof(SubtypeToken), "GetValue", isVirtual: true, isSealed: false, "a method of a public class its same-module subclass overrides");
        AssertSlot(typeof(SubtypeSpecialToken), "GetValue", isVirtual: true, isSealed: true, "the same-module override in a final class");
    }

    public void TestSameModuleOverrideOfPublicMemberDispatches()
    {
        using var circle = SubtypeShapeFactory.MakeCircle(6);
        AssertEqual("circle:6", circle.GetSummary(), "a public member overridden in the module must reach the subclass's Swift override through a base-typed reference");
        AssertEqual("plain-tag", circle.GetPlainTag(), "a non-virtual public member must still call Swift");

        using var plain = SubtypeShapeFactory.MakePlain();
        AssertEqual("shape:plain", plain.GetSummary(), "the base implementation must answer for a base instance");

        using var square = SubtypeShapeFactory.MakeSquare(5);
        AssertEqual(4, square.Corners, "an open property override must answer through the base-typed reference");
        AssertEqual("square-detail:5", square.Detail, "a public property overridden in the module must answer through the base-typed reference");
        AssertEqual("plain-detail", square.PlainDetail, "a non-virtual public property must still read Swift");

        using var hidden = SubtypeShapeFactory.MakeHidden();
        AssertEqual("circle:7", hidden.GetSummary(), "an unbound subclass must inherit the bound override's Swift dispatch");
    }

    public void TestPublicClassSameModuleSubclassDispatches()
    {
        using var special = SubtypeTokenFactory.MakeSpecial();
        AssertEqual(typeof(SubtypeSpecialToken), special.GetType(), "a same-module subclass of a public class must arrive as its own wrapper");
        AssertEqual(2, special.GetValue(), "the subclass's override must answer through the base-typed reference");
        AssertEqual(7, special.GetConstant(), "the inherited non-virtual member must still call Swift");

        using var plain = SubtypeTokenFactory.MakePlain();
        AssertEqual(1, plain.GetValue(), "the base implementation must answer for a base instance");
    }

    // --- C# name collisions along an override chain ---
    //
    // SubtypeNameMiddle declares, for each member SubtypeNameLeaf overrides on SubtypeNameRoot, a
    // different Swift member under the same C# name (`label(_:)` and `Label(_:)`, `color` and
    // `Color`, the method `kind()` and the property `getKind`, `weight(_:)` and `Weight(_:)`).
    // C# binds an `override` to the middle class's member, so the leaf's member hides it instead,
    // and each call reaches the Swift member the receiver's static type names. The middle's
    // `mark(at:)` is a Swift overload beside the inherited `mark(for:)`, so it is named apart
    // (`MarkAt`) and the inherited `Mark` stays reachable on the middle type, as in Swift.

    public void TestNameCollidingLeafDispatchesThroughTheRoot()
    {
        using var root = SubtypeNameFactory.MakeLeafAsRoot();
        AssertEqual(typeof(SubtypeNameLeaf), root.GetType(), "the leaf must arrive as its own wrapper");
        AssertEqual("leaf-label:1", root.Label(1), "the root's open method must reach the leaf's Swift override");
        AssertEqual("leaf-color", root.Color, "the root's open property must reach the leaf's Swift override");
        AssertEqual("leaf-kind", root.GetKind(), "the root's method must reach the leaf's Swift override past the middle's property of its C# name");
        AssertEqual(3, root.Weight(2), "the root's public method must reach the leaf's Swift override");
        AssertEqual("leaf-mark-for:3", root.Mark(3), "the root's labeled method must reach the leaf's Swift override");
        AssertEqual("leaf-label:1|leaf-color|leaf-kind|3|leaf-mark-for:3", SubtypeNameFactory.DescribeAsRoot(root),
            "Swift's own dispatch on the root type must agree");
    }

    public void TestNameCollidingLeafKeepsTheMiddleMembers()
    {
        using var middle = SubtypeNameFactory.MakeLeafAsMiddle();
        AssertEqual(typeof(SubtypeNameLeaf), middle.GetType(), "the leaf must arrive as its own wrapper");
        AssertEqual("middle-Label:1", middle.Label(1), "the middle's own method, which the leaf does not override, must answer");
        AssertEqual("middle-Color", middle.Color, "the middle's own property must answer");
        AssertEqual("middle-getKind", middle.GetKind, "the middle's property must answer, not the root's method of its C# name");
        AssertEqual(20, middle.Weight(2), "the middle's own public method must answer");
        AssertEqual("middle-mark-at:3", middle.MarkAt(3), "the middle's differently labeled overload must answer under its own name");
        AssertEqual("leaf-mark-for:3", middle.Mark(3), "the inherited labeled method must stay reachable on the middle type");
        AssertEqual("middle-Label:1|middle-Color|middle-getKind|20|middle-mark-at:3", SubtypeNameFactory.DescribeAsMiddle(middle),
            "Swift's own dispatch on the middle type must agree");
    }

    public void TestNameCollidingLeafMembersAnswerForTheLeaf()
    {
        using var leaf = new SubtypeNameLeaf();
        AssertEqual("leaf-label:1", leaf.Label(1), "the leaf's override must answer on the leaf type");
        AssertEqual("leaf-color", leaf.Color, "the leaf's property override must answer on the leaf type");
        AssertEqual("leaf-kind", leaf.GetKind(), "the leaf's method must answer on the leaf type");
        AssertEqual(3, leaf.Weight(2), "the leaf's public override must answer on the leaf type");
        AssertEqual("leaf-mark-for:3", leaf.Mark(3), "the leaf's labeled override must answer on the leaf type");
        using var plainRoot = new SubtypeNameRoot();
        AssertEqual("root-label:4", plainRoot.Label(4), "a root instance must answer with the root's member");
    }

    public void TestNullableAnnotationCollisionKeepsBothRoutes()
    {
        // `Root.route(SubtypeNameRoot)` and `Middle.Route(SubtypeNameRoot?)` are one C# signature.
        using var leaf = new SubtypeNameLeaf();
        AssertEqual("leaf-route", leaf.Route(leaf), "the leaf's override must answer on the leaf type");
        AssertEqual("leaf-route", ((SubtypeNameRoot)leaf).Route(leaf), "a root-typed call must reach the leaf's override");
        AssertEqual("middle-Route", ((SubtypeNameMiddle)leaf).Route(leaf), "a middle-typed call must reach the middle's own Route");
        AssertEqual("leaf-route|middle-Route", SubtypeNameFactory.RouteThroughRootAndMiddle(leaf),
            "Swift must see the same split");
        var method = typeof(SubtypeNameLeaf).GetMethod("Route", InstancePublic, new[] { typeof(SubtypeNameRoot) });
        AssertNotNull(method, "SubtypeNameLeaf.Route is bound");
        if (method != null)
            AssertEqual(typeof(SubtypeNameLeaf), method.GetBaseDefinition().DeclaringType, "SubtypeNameLeaf.Route declares its own member");
    }

    public void TestNameCollidingMembersOverrideOnlyTheSlotTheyShare()
    {
        // The leaf's members are new declarations, never overrides of the middle's.
        foreach (var (name, parameters) in new[] { ("Label", new[] { typeof(int) }), ("GetKind", System.Type.EmptyTypes),
                     ("Weight", new[] { typeof(int) }) })
        {
            var method = typeof(SubtypeNameLeaf).GetMethod(name, InstancePublic, parameters);
            AssertNotNull(method, $"SubtypeNameLeaf.{name} is bound");
            if (method != null)
                AssertEqual(typeof(SubtypeNameLeaf), method.GetBaseDefinition().DeclaringType, $"SubtypeNameLeaf.{name} declares its own member");
        }
        var color = typeof(SubtypeNameLeaf).GetProperty("Color", InstancePublic)?.GetMethod;
        AssertNotNull(color, "SubtypeNameLeaf.Color is bound");
        if (color != null)
            AssertEqual(typeof(SubtypeNameLeaf), color.GetBaseDefinition().DeclaringType, "SubtypeNameLeaf.Color declares its own member");
        var rootMark = typeof(SubtypeNameRoot).GetMethod("Mark", InstancePublic, new[] { typeof(int) });
        AssertNotNull(rootMark, "SubtypeNameRoot.Mark is bound");
        if (rootMark != null)
            AssertEqual(true, rootMark.IsVirtual && !rootMark.IsFinal, "SubtypeNameRoot.Mark (open mark(for:)) overridable");
        // The middle names its `mark(at:)` apart, so nothing between them takes the root's `Mark`
        // and the leaf's `mark(for:)` overrides it.
        var leafMark = typeof(SubtypeNameLeaf).GetMethod("Mark", InstancePublic, new[] { typeof(int) });
        AssertNotNull(leafMark, "SubtypeNameLeaf.Mark is bound");
        if (leafMark != null)
            AssertEqual(typeof(SubtypeNameRoot), leafMark.GetBaseDefinition().DeclaringType, "SubtypeNameLeaf.Mark overrides the root's slot");
        var middleWeight = typeof(SubtypeNameMiddle).GetMethod("Weight", InstancePublic, new[] { typeof(int) });
        AssertNotNull(middleWeight, "SubtypeNameMiddle.Weight is bound");
        if (middleWeight != null)
            AssertEqual(false, middleWeight.IsVirtual, "SubtypeNameMiddle.Weight (public weight(_:), never overridden) virtual");
    }

    public void TestLabelOnlyOverloadKeepsNoSlotForItsSibling()
    {
        // `mark(at:)` shares the root `mark(for:)`'s base name and parameter types, so it is named
        // apart (`MarkAt`); the leaf overrides only `mark(for:)`, so `mark(at:)` gets no slot.
        var mark = typeof(SubtypeNameMiddle).GetMethod("MarkAt", InstancePublic, new[] { typeof(int) });
        AssertNotNull(mark, "SubtypeNameMiddle.MarkAt is bound");
        if (mark != null)
            AssertEqual(false, mark.IsVirtual, "SubtypeNameMiddle.MarkAt (public mark(at:)) virtual");
    }

    private void AssertSlot(
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicMethods)] System.Type type,
        string name, bool isVirtual, bool isSealed, string what)
    {
        var method = type.GetMethod(name, InstancePublic, System.Type.EmptyTypes);
        AssertNotNull(method, $"{type.Name}.{name} is bound ({what})");
        if (method == null)
            return;
        AssertEqual(isVirtual, method.IsVirtual, $"{type.Name}.{name} virtual ({what})");
        AssertEqual(isSealed, method.IsFinal, $"{type.Name}.{name} sealed ({what})");
    }

    private void AssertPropertySlot(
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)] System.Type type,
        string name, bool isVirtual, bool isSealed, string what)
    {
        var getter = type.GetProperty(name, InstancePublic)?.GetMethod;
        AssertNotNull(getter, $"{type.Name}.{name} is bound ({what})");
        if (getter == null)
            return;
        AssertEqual(isVirtual, getter.IsVirtual, $"{type.Name}.{name} virtual ({what})");
        AssertEqual(isSealed, getter.IsFinal, $"{type.Name}.{name} sealed ({what})");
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
