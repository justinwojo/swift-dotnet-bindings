// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using Foundation;
using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.ObjCInterop;

/// <summary>
/// End-to-end gate for existentials of protocols declared in Objective-C and imported into Swift
/// (<c>any NSCopying</c>, <c>any NSObjectProtocol</c>). Such an existential is one object pointer,
/// exactly like a Swift-declared <c>@objc</c> protocol's, and the platform binding already projects
/// the protocol as an <c>I{Name}</c> interface over <c>INativeObject</c>. The members must therefore
/// surface as that interface (the explicit <c>INSCopying</c> locals below are the compile-time half
/// of the gate) and cross the boundary as the object's handle.
///
/// Before the fix the generator recognised only Swift-declared <c>@objc</c> protocols: these members
/// surfaced as <c>object</c>, and every call built a Swift existential container from the managed
/// value, which threw <see cref="System.InvalidCastException"/> for any platform object.
/// </summary>
public class ImportedObjCProtocolExistentialTests : TestBase
{
    public ImportedObjCProtocolExistentialTests(TestResults results) : base(results) { }

    /// <summary>A platform object passed where Swift takes <c>any NSCopying</c>.</summary>
    public void TestImportedProtocolParameterTakesPlatformObject()
    {
        using var text = new NSString("copying-param");
        AssertEqual("copying-param", TestLibFunctions.ImportedCopyingText(text),
            "Swift received the NSString handle through the imported-protocol existential");
    }

    /// <summary>The optional form takes both a present value and nil.</summary>
    public void TestImportedProtocolOptionalParameter()
    {
        using var text = new NSString("optional-param");
        AssertEqual("optional-param", TestLibFunctions.ImportedOptionalCopyingText(text),
            "a present optional imported-protocol argument reaches Swift");
        AssertEqual("<nil>", TestLibFunctions.ImportedOptionalCopyingText(null),
            "a null optional imported-protocol argument reaches Swift as nil");
    }

    /// <summary>A Swift-created object returned as <c>any NSCopying</c> projects as the platform interface.</summary>
    public void TestImportedProtocolReturnProjectsPlatformInterface()
    {
        INSCopying made = TestLibFunctions.MakeImportedCopying("made-in-swift");
        AssertNotNull(made, "the imported-protocol return materialized");
        AssertTrue(made is NSString, $"the returned object is the platform NSString (got {made.GetType().FullName})");
        AssertEqual("made-in-swift", made.ToString(), "the returned NSString carries the Swift text");
    }

    /// <summary>The optional return gives the object, or null for nil.</summary>
    public void TestImportedProtocolOptionalReturn()
    {
        INSCopying? present = TestLibFunctions.MakeOptionalImportedCopying("optional-return");
        AssertNotNull(present, "a present optional imported-protocol return materialized");
        AssertEqual("optional-return", present!.ToString(), "the optional return carries the Swift text");
        AssertNull(TestLibFunctions.MakeOptionalImportedCopying(null), "a nil optional return is null");
    }

    /// <summary>
    /// An object handed to Swift and straight back is the same managed peer: the return looks the
    /// handle up rather than wrapping it in a new object.
    /// </summary>
    public void TestImportedProtocolEchoPreservesIdentity()
    {
        using var text = new NSString("echo-identity");
        for (int i = 0; i < 3; i++)
        {
            INSCopying back = TestLibFunctions.EchoImportedCopying(text);
            AssertTrue(ReferenceEquals(text, back), $"pass {i}: the echoed object is the original peer");
        }
        AssertEqual("echo-identity", text.ToString(), "the original object survives the echoes");
    }

    /// <summary><c>NSObjectProtocol</c> projects as the platform's <c>INSObjectProtocol</c>.</summary>
    public void TestNSObjectProtocolParameter()
    {
        using var text = new NSString("object-protocol");
        INSObjectProtocol asProtocol = text;
        AssertEqual("object-protocol", TestLibFunctions.ImportedObjectProtocolDescription(asProtocol),
            "Swift read description through the NSObjectProtocol existential");
    }

    /// <summary>A stored optional imported-protocol property: set, read back, and clear.</summary>
    public void TestImportedProtocolStoredProperty()
    {
        var slot = new ImportedCopyingSlot();
        AssertNull(slot.Item, "a fresh slot holds nil");
        AssertEqual("<nil>", slot.ItemText, "Swift sees the fresh slot as nil");

        using var text = new NSString("stored");
        slot.Item = text;
        AssertEqual("stored", slot.ItemText, "Swift sees the value the setter stored");
        INSCopying? read = slot.Item;
        AssertTrue(ReferenceEquals(text, read), "the getter returns the peer that was stored");

        slot.Item = null;
        AssertNull(slot.Item, "clearing the slot stores nil");
        AssertEqual("<nil>", slot.ItemText, "Swift sees the cleared slot as nil");
    }

    /// <summary>
    /// A Swift class conforming to an imported protocol keeps that conformance in C#: it is an
    /// <c>INSCopying</c> (compile-time) and passes where Swift takes <c>any NSCopying</c>.
    /// </summary>
    public void TestSwiftClassKeepsImportedConformance()
    {
        using var thing = new ImportedCopyingThing("conforming-thing");
        INSCopying asCopying = thing;
        AssertEqual("conforming-thing", TestLibFunctions.ImportedCopyingText(asCopying),
            "the Swift class conforming to NSCopying passes as the imported-protocol existential");
        AssertTrue(ReferenceEquals(thing, TestLibFunctions.EchoImportedCopying(thing)),
            "echoing the Swift class through the imported protocol returns the same peer");
    }

    /// <summary>
    /// Accepted limitation, pinned: the interface's required members are not forwarded to the
    /// Swift implementation. Swift and Objective-C callers reach it through the object, but a managed
    /// call through the platform interface lands on the platform's default body, which throws.
    /// </summary>
    public void TestImportedConformanceRequiredMemberIsNotForwarded()
    {
        using var thing = new ImportedCopyingThing("required-member");
        INSCopying asCopying = thing;
        AssertThrows<You_Should_Not_Call_base_In_This_Method>(() => asCopying.Copy(null),
            "a managed call of a required member through the interface is not forwarded");
    }

    /// <summary>
    /// A C# implementation of a Swift protocol receives imported-protocol arguments, the optional
    /// one as a nullable pointer (present and nil), and hands back an owned value.
    /// </summary>
    public void TestImportedProtocolReceiverPositions()
    {
        var receiver = new RecordingCopyingReceiver("current-text");
        using var text = new NSString("receiver-arg");

        AssertEqual("cs:receiver-arg", TestLibFunctions.DeliverImportedCopying(receiver, text),
            "the non-optional argument reaches the C# receiver");
        AssertTrue(ReferenceEquals(text, receiver.Last), "the receiver argument is the original peer");

        for (int i = 0; i < 3; i++)
        {
            AssertEqual("cs:receiver-arg", TestLibFunctions.DeliverOptionalImportedCopying(receiver, text),
                $"pass {i}: a present optional argument reaches the C# receiver as the object");
            AssertTrue(ReferenceEquals(text, receiver.Last), $"pass {i}: the optional argument is the original peer");
            AssertEqual("cs:<nil>", TestLibFunctions.DeliverOptionalImportedCopying(receiver, null),
                $"pass {i}: a nil optional argument reaches the C# receiver as null");
        }

        for (int i = 0; i < 3; i++)
            AssertEqual("current-text", TestLibFunctions.ReadImportedCopyingCurrent(receiver),
                $"pass {i}: Swift reads the value the C# receiver returns");
    }

    /// <summary>A Swift conformer, vended to C# and handed back to Swift.</summary>
    public void TestImportedProtocolSwiftReceiverRoundTrips()
    {
        var receiver = TestLibFunctions.MakeSwiftImportedCopyingReceiver("swift-current");
        AssertEqual("swift-current", TestLibFunctions.ReadImportedCopyingCurrent(receiver),
            "Swift reads its own conformer's value");
        using var text = new NSString("to-swift");
        AssertEqual("swift:to-swift", TestLibFunctions.DeliverImportedCopying(receiver, text),
            "Swift's own conformer receives the argument");
        AssertEqual("swift:<nil>", TestLibFunctions.DeliverOptionalImportedCopying(receiver, null),
            "Swift's own conformer receives nil");
    }

    /// <summary>
    /// C# reads a requirement returning the imported protocol off a Swift conformer: the witness
    /// call hands back one object pointer, which surfaces as the platform object itself.
    /// </summary>
    public void TestImportedProtocolSwiftReceiverGetter()
    {
        var receiver = TestLibFunctions.MakeSwiftImportedCopyingReceiver("swift-getter");
        for (int i = 0; i < 3; i++)
        {
            var current = receiver.CurrentCopying;
            AssertTrue(current is NSString, $"pass {i}: the getter returns the platform object (got {current?.GetType().Name ?? "null"})");
            AssertEqual("swift-getter", current?.ToString(), $"pass {i}: the getter returns the Swift conformer's value");
        }
    }

    private sealed class RecordingCopyingReceiver : IImportedCopyingReceiver
    {
        private readonly string _current;
        public INSCopying? Last;
        public RecordingCopyingReceiver(string current) => _current = current;
        public string Receive(INSCopying value) { Last = value; return "cs:" + value.ToString(); }
        public string ReceiveOptional(INSCopying? value) { Last = value; return "cs:" + (value?.ToString() ?? "<nil>"); }
        public INSCopying CurrentCopying => new NSString(_current);
    }
}
