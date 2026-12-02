// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Types;

/// <summary>
/// Members whose Swift name is a keyword (<c>`default`</c>, <c>`repeat`</c>, <c>`init`</c>) or whose
/// C# name differs from their Swift name (<c>lock</c>, stored as <c>_lock</c>). Generated Swift has to
/// reach each one under its Swift spelling, escaped where Swift needs it; a wrapper that spells the C#
/// name fails to compile and the member is withdrawn, so these calls would not bind. Every member
/// returns a value only it computes, so a call that reaches another member fails.
/// </summary>
public class KeywordNamedMemberTests : TestBase
{
    public KeywordNamedMemberTests(TestResults results) : base(results) { }

    public void TestGenericClassKeywordPropertiesReadAndWrite()
    {
        using var slot = new KeywordGenericSlot<string>("x");
        AssertEqual("d", slot.Default, "default reads its initial value");
        AssertEqual("r", slot.Repeat, "repeat reads its initial value");
        AssertEqual(3, slot.Init, "init reads its initial value");

        slot.Default = "D";
        slot.Repeat = "R";
        slot.Init = 9;
        AssertEqual("D", slot.Default, "default reads back what was written");
        AssertEqual("R", slot.Repeat, "repeat reads back what was written");
        AssertEqual(9, slot.Init, "init reads back what was written");
        AssertEqual("D|R|9", slot.GetJoined(), "Swift sees each write in its own property");
    }

    public void TestClassPropertyNamedInitReadsAndWrites()
    {
        using var holder = new KeywordInitHolder();
        AssertEqual(5, holder.Init, "init reads its initial value");
        holder.Init = 15;
        AssertEqual(15, holder.Init, "init reads back what was written");
        AssertEqual(15 + KeywordInitShared.Init, holder.GetTotal(), "Swift sees the write");
    }

    public void TestStaticPropertyNamedInitReadsAndWrites()
    {
        var original = KeywordInitShared.Init;
        AssertEqual(6, original, "the static init reads its initial value");
        try
        {
            KeywordInitShared.Init = 16;
            AssertEqual(16, KeywordInitShared.Init, "the static init reads back what was written");
            using var holder = new KeywordInitHolder();
            AssertEqual(holder.Init + 16, holder.GetTotal(), "Swift sees the static write");
        }
        finally
        {
            KeywordInitShared.Init = original;
        }
    }

    public void TestStructPropertyNamedInitReadsAndWrites()
    {
        using var value = new KeywordInitValue();
        AssertEqual(7, value.Init, "init reads its initial value");
        value.Init = 21;
        AssertEqual(21, value.Init, "init reads back what was written");
        AssertEqual(42, value.GetDoubled(), "Swift sees the write");
    }

    public void TestSimpleEnumCaseNamedInitRoundTrips()
    {
        AssertEqual(KeywordInitCase.Init, TestLibFunctions.KeywordInitCaseMake(true), "Swift's .init arrives as Init");
        AssertEqual(KeywordInitCase.Other, TestLibFunctions.KeywordInitCaseMake(false), "Swift's .other arrives as Other");
        AssertEqual(11, KeywordInitCase.Init.GetCode(), "Init reaches Swift as .init");
        AssertEqual(12, KeywordInitCase.Other.GetCode(), "Other reaches Swift as .other");
    }

    public void TestPayloadEnumCaseNamedInitConstructsAndReads()
    {
        using var choice = KeywordInitChoice.Init(5);
        AssertTrue(choice.TryGetInit(out var payload), "the case reads back as init");
        AssertEqual(5, payload, "the payload round-trips");
        AssertEqual(25, choice.Code, "Swift sees .init(5)");

        var other = KeywordInitChoice.Other;
        AssertFalse(other.TryGetInit(out _), "another case is not init");
        AssertEqual(30, other.Code, "Swift sees .other");
    }

    public void TestConstrainedExtensionKeywordMembersReachTheirSwiftMembers()
    {
        using var shelf = TestLibFunctions.KeywordShelfMake(10);
        AssertEqual(11, shelf.Get_lock(), "Get_lock is lock(), value + 1, named like any zero-argument lock()");
        AssertEqual(20, shelf.Get_default(), "Get_default is default(), value * 2");
        AssertEqual(110, shelf.GetRepeat(), "GetRepeat is the repeat getter, value + 100");
        AssertEqual(210, shelf.GetInit(), "GetInit is the init getter, value + 200");
    }

    public void TestProtocolExtensionDefaultsNamedAfterKeywords()
    {
        using var defaulted = new KeywordLockableDefaulted();
        AssertEqual(41, defaulted.Get_lock(), "Get_lock is the extension's lock()");
        AssertEqual(6, defaulted._default(3), "_default is the extension's default(for:), offset * 2");
#pragma warning disable CS0618 // the renamed member's forwarder is what this asserts
        AssertEqual(41, defaulted.Lock(), "the former name forwards to the same member");
#pragma warning restore CS0618
        AssertEqual(410006, TestLibFunctions.KeywordLockableRead(defaulted), "Swift reaches both defaults");
        var ran = false;
        AssertEqual(1, defaulted._checked(() => ran = true), "_checked is the extension's checked(_:)");
        AssertTrue(ran, "Swift called the closure");
        var value = 10;
        AssertEqual(15, defaulted._fixed(ref value), "_fixed is the extension's fixed(_:)");
        AssertEqual(15, value, "Swift wrote the inout value back");
    }

    public void TestRenamedExtensionMethodsKeepTheirFormerNames()
    {
        using var defaulted = new KeywordLockableDefaulted();
#pragma warning disable CS0618 // the renamed members' forwarders are what this asserts
        var ran = false;
        AssertEqual(1, defaulted.Checked(() => ran = true), "Checked forwards to the closure-bridged _checked");
        AssertTrue(ran, "Swift called the closure through the forwarder");
        var value = 1;
        AssertEqual(6, defaulted.Fixed(ref value), "Fixed forwards to _fixed");
        AssertEqual(6, value, "the forwarder passes the inout value on");
#pragma warning restore CS0618
    }

    public void TestOwnKeywordRequirementsShareTheDefaultsNames()
    {
        using var own = new KeywordLockableOwn();
        AssertEqual(7, own.Get_lock(), "Get_lock is the type's own lock()");
        AssertEqual(1003, own._default(3), "_default is the type's own default(for:), offset + 1000");
        AssertEqual(71003, TestLibFunctions.KeywordLockableRead(own), "Swift reaches both of the type's members");
    }
}
