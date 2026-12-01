// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Marshalling;

/// <summary>
/// Exercises Swift string marshalling through class methods, raw-value enums and large buffers.
/// </summary>
public class StringMarshallingTests : TestBase
{
    public StringMarshallingTests(TestResults results) : base(results) { }

    public void TestAsciiStringRoundTrip()
    {
        var dog = TestLibFunctions.CreateAnimal("TestDog", "Woof");
        AssertEqual("Animal: TestDog", dog.GetDescribe(), "Animal.GetDescribe preserves the ASCII name");

        var cat = TestLibFunctions.CreateAnimal("Cat", "Meow");
        AssertEqual("Cat says Meow", cat.GetSpeak(), "Animal.GetSpeak preserves both ASCII arguments");

        var spaced = TestLibFunctions.CreateAnimal("Name With Spaces", "Sound!");
        AssertEqual("Animal: Name With Spaces", spaced.GetDescribe(), "Animal.GetDescribe preserves spaces in the name");
    }

    public void TestUnicodeJapanese()
    {
        var animal = TestLibFunctions.CreateAnimal("犬", "ワンワン");
        AssertEqual("犬 says ワンワン", animal.GetSpeak(), "Animal.GetSpeak preserves the Japanese name and sound");
    }

    public void TestUnicodeGreetingRawValues()
    {
        AssertEqual("👋", Greeting.Emoji.RawValue.ToString(), "Greeting.Emoji preserves the emoji");
        AssertEqual("안녕하세요", Greeting.Korean.RawValue.ToString(), "Greeting.Korean preserves the Korean text");
        AssertEqual("Hello 世界!", Greeting.Mixed.RawValue.ToString(), "Greeting.Mixed preserves the ASCII and CJK text");
    }

    public void TestLogLevelRawValueRoundTrip()
    {
        AssertTrue(TestLibFunctions.ValidateLogLevelRoundTrip("[INFO]"), "ValidateLogLevelRoundTrip accepts [INFO]");
        foreach (var raw in new[] { "[DEBUG]", "[WARN]", "[ERROR]", "[CRITICAL]" })
            AssertTrue(TestLibFunctions.ValidateLogLevelRoundTrip(raw), $"ValidateLogLevelRoundTrip accepts {raw}");

        AssertFalse(TestLibFunctions.ValidateLogLevelRoundTrip("INVALID"), "ValidateLogLevelRoundTrip rejects INVALID");
        AssertFalse(TestLibFunctions.ValidateLogLevelRoundTrip(""), "ValidateLogLevelRoundTrip rejects the empty string");
    }

    public void TestStringEnumRawValueFactories()
    {
        var info = LogLevel.FromRawValue("[INFO]");
        AssertNotNull(info, "LogLevel.FromRawValue accepts [INFO]");
        AssertEqual("[INFO]", info!.RawValue.ToString(), "LogLevel.FromRawValue round-trips [INFO]");
        AssertNull(LogLevel.FromRawValue("BOGUS"), "LogLevel.FromRawValue rejects BOGUS");

        var hello = Greeting.FromRawValue("Hello");
        AssertNotNull(hello, "Greeting.FromRawValue accepts Hello");
        AssertEqual("Hello", hello!.RawValue.ToString(), "Greeting.FromRawValue round-trips Hello");

        var japanese = Greeting.FromRawValue("こんにちは");
        AssertNotNull(japanese, "Greeting.FromRawValue accepts the Japanese greeting");
        AssertEqual("こんにちは", japanese!.RawValue.ToString(), "Greeting.FromRawValue round-trips the Japanese greeting");
    }

    public void TestStatusCodeFromRawValue()
    {
        var ok = StatusCode.FromRawValue("OK");
        AssertNotNull(ok, "StatusCode.FromRawValue accepts OK");
        AssertEqual("OK", ok!.RawValue.ToString(), "StatusCode.FromRawValue round-trips OK");

        var notFound = StatusCode.FromRawValue("NOT_FOUND");
        AssertNotNull(notFound, "StatusCode.FromRawValue accepts NOT_FOUND");
        AssertEqual("NOT_FOUND", notFound!.RawValue.ToString(), "StatusCode.FromRawValue round-trips NOT_FOUND");

        AssertNull(StatusCode.FromRawValue("INVALID_CODE"), "StatusCode.FromRawValue rejects INVALID_CODE");
    }

    public void TestEmptyAndWhitespaceStrings()
    {
        AssertEqual("", EdgeCaseStrings.Empty.RawValue.ToString(), "EdgeCaseStrings.Empty preserves the empty string");
        AssertEqual(" ", EdgeCaseStrings.SingleSpace.RawValue.ToString(), "EdgeCaseStrings.SingleSpace preserves one space");
        AssertEqual("   ", EdgeCaseStrings.MultipleSpaces.RawValue.ToString(), "EdgeCaseStrings.MultipleSpaces preserves three spaces");
        AssertEqual("\t", EdgeCaseStrings.Tab.RawValue.ToString(), "EdgeCaseStrings.Tab preserves the tab");
        AssertEqual("\n", EdgeCaseStrings.Newline.RawValue.ToString(), "EdgeCaseStrings.Newline preserves the newline");

        var empty = EdgeCaseStrings.FromRawValue("");
        AssertNotNull(empty, "EdgeCaseStrings.FromRawValue accepts the empty string");
        AssertEqual("", empty!.RawValue.ToString(), "EdgeCaseStrings.FromRawValue round-trips the empty string");

        var normal = EdgeCaseStrings.FromRawValue("normal");
        AssertNotNull(normal, "EdgeCaseStrings.FromRawValue accepts normal");
        AssertEqual("normal", normal!.RawValue.ToString(), "EdgeCaseStrings.FromRawValue round-trips normal");
    }

    public void TestCaseSensitiveStrings()
    {
        AssertEqual("value", CaseSensitiveEnum.Lower.RawValue.ToString(), "CaseSensitiveEnum.Lower preserves lowercase");
        AssertEqual("VALUE", CaseSensitiveEnum.Upper.RawValue.ToString(), "CaseSensitiveEnum.Upper preserves uppercase");
        AssertEqual("Value", CaseSensitiveEnum.Mixed.RawValue.ToString(), "CaseSensitiveEnum.Mixed preserves mixed case");
        AssertEqual("valueCase", CaseSensitiveEnum.Camel.RawValue.ToString(), "CaseSensitiveEnum.Camel preserves camel case");
        AssertEqual("ValueCase", CaseSensitiveEnum.Pascal.RawValue.ToString(), "CaseSensitiveEnum.Pascal preserves Pascal case");

        var lower = CaseSensitiveEnum.FromRawValue("value");
        AssertNotNull(lower, "CaseSensitiveEnum.FromRawValue accepts lowercase value");
        AssertEqual("value", lower!.RawValue.ToString(), "CaseSensitiveEnum.FromRawValue preserves lowercase value");

        var upper = CaseSensitiveEnum.FromRawValue("VALUE");
        AssertNotNull(upper, "CaseSensitiveEnum.FromRawValue accepts uppercase VALUE");
        AssertEqual("VALUE", upper!.RawValue.ToString(), "CaseSensitiveEnum.FromRawValue preserves uppercase VALUE");
    }

    public void TestGetLogLevelRaw()
    {
        AssertEqual("[DEBUG]", TestLibFunctions.GetLogLevelRaw(LogLevel.Debug), "GetLogLevelRaw extracts Debug");
        AssertEqual("[CRITICAL]", TestLibFunctions.GetLogLevelRaw(LogLevel.Critical), "GetLogLevelRaw extracts Critical");
    }

    public void TestLongStringViaAnimal()
    {
        foreach (var (character, length, sound) in new[] { ('A', 1024, "Sound"), ('B', 65_536 + 100, "X") })
        {
            var name = new string(character, length);
            var animal = TestLibFunctions.CreateAnimal(name, sound);
            AssertTrue(animal.GetDescribe() == $"Animal: {name}", $"Animal.GetDescribe preserves the {length}-byte ASCII buffer");
        }
    }
}
