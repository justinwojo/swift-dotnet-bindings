// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using Swift.Runtime;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.ObjCInterop;

/// <summary>
/// An <c>@objc</c> protocol existential handed from Swift to C# must resolve to the managed peer
/// that already exists for the object, so a delegate can recognise the object that called it
/// (<c>sender is ObjCShapeThing</c>, reference equality). A fresh protocol proxy is only the
/// fallback for an object C# has never seen.
///
/// Before the fix every such pointer was wrapped in a new proxy: the callback arguments and the
/// forward return below were never the C#-constructed object.
/// </summary>
public class ObjCExistentialPeerIdentityTests : TestBase
{
    public ObjCExistentialPeerIdentityTests(TestResults results) : base(results) { }

    /// <summary>A forward return of an object C# created gives back that object.</summary>
    public void TestForwardReturnResolvesExistingPeer()
    {
        using var thing = new ObjCShapeThing(11);
        for (int i = 0; i < 3; i++)
        {
            var back = TestLibFunctions.PassThroughObjCShape(thing);
            AssertTrue(ReferenceEquals(thing, back),
                $"pass {i}: the returned existential is the original peer (got {back.GetType().Name})");
        }
        AssertEqual(11, thing.Tag, "the original object survives the owned returns");
    }

    /// <summary>The argument of an <c>@objc</c> callback is the existing peer.</summary>
    public void TestObjCCallbackArgumentIsExistingPeer()
    {
        using var thing = new ObjCShapeThing(12);
        var observer = new RecordingObserver();
        TestLibFunctions.NotifyObjCShapeObserver(observer, thing);
        AssertTrue(observer.Last is ObjCShapeThing,
            $"the callback argument is the concrete peer type (got {observer.Last?.GetType().Name ?? "null"})");
        AssertTrue(ReferenceEquals(thing, observer.Last), "the callback argument is the original peer");
    }

    /// <summary>The argument of a Swift-protocol callback is the existing peer too.</summary>
    public void TestReceiverArgumentIsExistingPeer()
    {
        using var thing = new ObjCShapeThing(13);
        var receiver = new RecordingReceiver(thing);
        TestLibFunctions.DeliverObjCShapeToReceiver(receiver, thing);
        AssertTrue(ReferenceEquals(thing, receiver.Last),
            $"the receiver argument is the original peer (got {receiver.Last?.GetType().Name ?? "null"})");
    }

    /// <summary>An object C# has never seen still projects, through the protocol proxy.</summary>
    public void TestSwiftVendedObjectStillProjects()
    {
        var vended = TestLibFunctions.MakeObjCShape(14);
        AssertEqual(14, vended.Tag, "a Swift-vended conformer reads through its projection");
        var back = TestLibFunctions.PassThroughObjCShape(vended);
        AssertEqual(14, back.Tag, "passing the Swift-vended conformer through keeps its identity in Swift");

        var observer = new RecordingObserver();
        TestLibFunctions.NotifyObjCShapeObserver(observer, vended);
        AssertEqual(14, observer.Last?.Tag ?? -1, "the callback reads a Swift-vended argument");
    }

    /// <summary>
    /// An optional <c>@objc</c> existential argument is one nullable pointer: a present object
    /// reaches the C# receiver as its peer, nil as null.
    /// </summary>
    public void TestOptionalReceiverArgument()
    {
        using var thing = new ObjCShapeThing(15);
        var receiver = new RecordingOptionalReceiver();
        for (int i = 0; i < 3; i++)
        {
            AssertEqual(15, TestLibFunctions.DeliverOptionalObjCShape(receiver, thing),
                $"pass {i}: a present optional argument reaches the C# receiver");
            AssertTrue(ReferenceEquals(thing, receiver.LastShape), $"pass {i}: the optional argument is the original peer");
            AssertEqual(-1, TestLibFunctions.DeliverOptionalObjCShape(receiver, null),
                $"pass {i}: a nil optional argument reaches the C# receiver as null");
            AssertNull(receiver.LastShape, $"pass {i}: the receiver recorded null");
        }
    }

    /// <summary>
    /// A Swift conformer's optional <c>@objc</c> existential property, read from C# through the
    /// witness table, is the object Swift holds: its peer when C# made it, null when nil.
    /// </summary>
    public void TestSwiftOptionalReceiverReadsBack()
    {
        using var thing = new ObjCShapeThing(16);
        var receiver = TestLibFunctions.MakeSwiftObjCShapeOptionalReceiver();
        AssertNull(receiver.LastShape, "a fresh Swift receiver holds nil");
        AssertEqual(16, TestLibFunctions.DeliverOptionalObjCShape(receiver, thing), "Swift's own conformer receives the object");
        for (int i = 0; i < 3; i++)
            AssertTrue(ReferenceEquals(thing, receiver.LastShape),
                $"pass {i}: the witness-dispatched read is the original peer (got {receiver.LastShape?.GetType().Name ?? "null"})");
        AssertEqual(16, thing.Tag, "the original object survives the reads");
    }

    /// <summary>
    /// A C# receiver hands Swift back a Swift object it holds (one it built, or the very argument
    /// Swift passed it). The object is its own <c>@objc</c> existential: it crosses as its pointer,
    /// with no Swift box (the <c>@objc</c> conformance has no witness table to box it with).
    /// </summary>
    public void TestReceiverReturnsASwiftObjectItHolds()
    {
        using var thing = new ObjCShapeThing(17);
        var holding = new RecordingReceiver(thing);
        for (int i = 0; i < 3; i++)
            AssertEqual(17, TestLibFunctions.ReadObjCShapeReceiverCurrentTag(holding),
                $"pass {i}: Swift reads the C#-built object the receiver returns");

        // The receiver keeps the argument Swift passed it and returns that: first a C#-built peer...
        var echoing = new EchoingReceiver();
        TestLibFunctions.DeliverObjCShapeToReceiver(echoing, thing);
        AssertTrue(ReferenceEquals(thing, echoing.LastReceived),
            $"the callback argument is the original peer (got {echoing.LastReceived?.GetType().Name ?? "null"})");
        for (int i = 0; i < 3; i++)
            AssertEqual(17, TestLibFunctions.ReadObjCShapeReceiverCurrentTag(echoing),
                $"pass {i}: Swift reads back the peer the receiver kept");

        // ...then a Swift-made object, which has no peer and arrives as a borrowed proxy.
        TestLibFunctions.FireObjCShapeReceiver(echoing, 18);
        AssertTrue(echoing.LastReceived is ISwiftObject,
            $"the callback argument is a Swift object (got {echoing.LastReceived?.GetType().Name ?? "null"})");
        for (int i = 0; i < 3; i++)
            AssertEqual(18, TestLibFunctions.ReadObjCShapeReceiverCurrentTag(echoing),
                $"pass {i}: Swift reads back the proxy the receiver kept");
        AssertEqual(17, thing.Tag, "the C#-built object survives the reads");
    }

    /// <summary>
    /// A disposed proxy has released the object it named, so it lends Swift no pointer: handing
    /// it back (from a receiver, as an argument) is refused rather than retaining freed memory.
    /// </summary>
    public void TestDisposedProxyLendsNoPointer()
    {
        var shape = TestLibFunctions.MakeObjCShape(19);
        AssertFalse(shape is ObjCShapeThing, $"a Swift-made shape has no peer (got {shape.GetType().Name})");
        AssertEqual(19, shape.Tag, "the live proxy reads through");
        ((IDisposable)shape).Dispose();
        AssertThrows<ObjectDisposedException>(() => SwiftHandleGuard.GetLiveHandle((ISwiftObject)shape),
            "a disposed proxy must not lend its released pointer");
    }

    private sealed class EchoingReceiver : IObjCShapeReceiver
    {
        public IObjCClassBoundShape? LastReceived;
        public IObjCClassBoundShape CurrentShape => LastReceived!;
        public void DidReceive(IObjCClassBoundShape shape) => LastReceived = shape;
    }

    private sealed class RecordingOptionalReceiver : IObjCShapeOptionalReceiver
    {
        public IObjCClassBoundShape? LastShape { get; private set; }
        public int DidReceiveOptional(IObjCClassBoundShape? shape) { LastShape = shape; return shape?.Tag ?? -1; }
    }

    private sealed class RecordingObserver : IObjCShapeObserver
    {
        public IObjCClassBoundShape? Last;
        public void Observe(IObjCClassBoundShape shape) => Last = shape;
    }

    private sealed class RecordingReceiver : IObjCShapeReceiver
    {
        public IObjCClassBoundShape? Last;
        public RecordingReceiver(IObjCClassBoundShape current) => CurrentShape = current;
        public IObjCClassBoundShape CurrentShape { get; }
        public void DidReceive(IObjCClassBoundShape shape) => Last = shape;
    }
}
