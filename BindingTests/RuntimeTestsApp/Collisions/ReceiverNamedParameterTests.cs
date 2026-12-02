// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Collisions;

/// <summary>
/// Parameters spelled like the local a generated Swift wrapper rebuilds the receiver into
/// (<c>obj</c>, and <c>__sbwSelf</c> on the protocol-extension lane). Unreserved, the local shadowed
/// the argument: the member was withdrawn when the types differed, and the receiver was passed for
/// the argument when they agreed. Each answer below differs between the two readings.
/// </summary>
public class ReceiverNamedParameterTests : TestBase
{
    public ReceiverNamedParameterTests(TestResults results) : base(results) { }

    public void TestStructMembersKeepTheObjArgument()
    {
        using var receiver = new ObjNamedPoint(3);
        using var argument = new ObjNamedPoint(10);
        AssertEqual(7, receiver.Offset(argument), "offset(obj:) reads the argument, not the receiver");
        AssertEqual(7, receiver[argument], "subscript(obj:) reads the argument, not the receiver");
        AssertEqual(7, receiver.CheckedOffset(argument), "checkedOffset(obj:) reads the argument, not the receiver");
        AssertEqual("hi:3", receiver.Labeled("hi"), "labeled(obj:) passes the String argument");
    }

    public void TestClassMembersKeepTheObjArgument()
    {
        using var receiver = new ObjNamedCounter(4);
        using var argument = new ObjNamedCounter(20);
        AssertEqual(16, receiver.Offset(argument), "offset(obj:) reads the argument, not the receiver");
        AssertEqual(16, receiver[argument], "subscript(obj:) reads the argument, not the receiver");
        AssertEqual(16, receiver.CheckedOffset(argument), "checkedOffset(obj:) reads the argument, not the receiver");
        AssertEqual("hi:4", receiver.Labeled("hi"), "labeled(obj:) passes the String argument");
    }

    public void TestProtocolExtensionMembersKeepReceiverNamedArguments()
    {
        using var box = new ObjNamedScaledBox(6);
        AssertEqual(42, box.Scaled(7), "scaled(obj:) multiplies by the argument");
        AssertEqual(605, box.Blended(5), "blended(__sbwSelf:) adds the argument");
    }
}
