// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System;
using System.Threading.Tasks;
using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Types;

/// <summary>
/// A C# enum value is a bare integer, so <c>default</c>, a cast or a deserializer can produce one that
/// names no Swift case. Handed to Swift, the wrapper has no case to turn it into and traps, which no
/// C# try/catch survives; the binding must refuse it in managed code with an
/// <see cref="ArgumentOutOfRangeException"/> naming the type and the value. <c>InvalidValueMode</c> is
/// resilient (constants keyed by case name, so no case is 0); <c>InvalidValueFrozenMode</c> is frozen
/// (constants are declaration indices 0 and 1). Fixture: Enums/InvalidEnumValues.swift.
/// </summary>
public class InvalidEnumValueTests : TestBase
{
    public InvalidEnumValueTests(TestResults results) : base(results) { }

    private void AssertRefused(Action call, string typeName, long value, string what)
    {
        try
        {
            call();
            AssertTrue(false, $"{what} reached Swift with a value that names no case");
        }
        catch (ArgumentOutOfRangeException e)
        {
            AssertTrue(e.Message.Contains(typeName, StringComparison.Ordinal), $"{what} names the enum type: {e.Message}");
            AssertTrue(e.Message.Contains(value.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal),
                $"{what} names the value: {e.Message}");
        }
    }

    public void TestReceiverNamingNoCase_ThrowsBeforeSwift()
    {
        AssertRefused(() => default(InvalidValueMode).Code(), "InvalidValueMode", 0, "A synchronous member of a value naming no case");
        AssertRefused(() => ((InvalidValueFrozenMode)7).Code(), "InvalidValueFrozenMode", 7, "A synchronous member of a frozen enum value naming no case");
    }

    public async Task TestAsyncReceiverNamingNoCase_ThrowsBeforeSwift()
    {
        Exception? caught = null;
        try
        {
            await WithTimeout(default(InvalidValueMode).SlowCodeAsync(), DefaultAsyncTimeout);
        }
        catch (Exception e)
        {
            caught = e;
        }
        AssertTrue(caught is ArgumentOutOfRangeException,
            $"an async member of a value naming no case throws ArgumentOutOfRangeException, got {caught?.GetType().Name ?? "no exception"}");
        AssertTrue(caught?.Message.Contains("InvalidValueMode", StringComparison.Ordinal) == true,
            $"the exception names the enum type: {caught?.Message}");
    }

    public void TestArgumentNamingNoCase_ThrowsBeforeSwift()
    {
        using var consumer = new InvalidValueModeConsumer();
        AssertRefused(() => consumer.Take(default), "InvalidValueMode", 0, "A method argument naming no case");
        AssertRefused(() => consumer.TakeFrozen((InvalidValueFrozenMode)7), "InvalidValueFrozenMode", 7, "A frozen-enum argument naming no case");
        AssertRefused(() => InvalidValueModeExtensions.Describe(default), "InvalidValueMode", 0, "A static member's argument naming no case");
        AssertRefused(() => consumer.TakeAll(new[] { InvalidValueMode.Alpha, default }), "InvalidValueMode", 0,
            "An array element naming no case");
    }

    public async Task TestEveryCase_PassesThrough()
    {
        using var consumer = new InvalidValueModeConsumer();
        AssertEqual(1, InvalidValueMode.Alpha.Code(), "a named case reaches the synchronous member");
        AssertEqual(2, InvalidValueMode.Beta.Code(), "the other case reaches the synchronous member");
        AssertEqual(2, await WithTimeout(InvalidValueMode.Beta.SlowCodeAsync(), DefaultAsyncTimeout), "a named case reaches the async member");
        AssertEqual(1, consumer.Take(InvalidValueMode.Alpha), "a named case reaches a method argument");
        AssertEqual(20, InvalidValueModeExtensions.Describe(InvalidValueMode.Beta), "a named case reaches a static member's argument");
        AssertEqual(1, InvalidValueFrozenMode.First.Code(), "the frozen enum's 0 is its first case");
        AssertEqual(2, consumer.TakeFrozen(InvalidValueFrozenMode.Second), "a frozen case reaches a method argument");
        AssertEqual(3, consumer.TakeAll(new[] { InvalidValueMode.Alpha, InvalidValueMode.Beta }), "named cases reach an array argument");
    }
}
