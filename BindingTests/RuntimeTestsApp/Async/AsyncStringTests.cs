// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using Swift;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Async;

/// <summary>
/// Tests async string and array return marshalling, including empty and Unicode values.
/// </summary>
public class AsyncStringTests : TestBase
{
    public AsyncStringTests(TestResults results) : base(results) { }

    public async Task TestAsyncGetString()
    {
        var worker = new AsyncStringWorker("test");
        var greeting = await WithTimeout(worker.GetStringAsync(), DefaultAsyncTimeout);
        AssertEqual("test: Hello", greeting, "GetStringAsync preserves the receiver prefix");

        var unicodeWorker = new AsyncStringWorker("utf8");
        var unicode = await WithTimeout(unicodeWorker.GetUnicodeStringAsync(), DefaultAsyncTimeout);
        AssertEqual("utf8: こんにちは 世界 🌍", unicode, "GetUnicodeStringAsync preserves Unicode text");

        var empty = await WithTimeout(worker.GetEmptyStringAsync(), DefaultAsyncTimeout);
        AssertEqual("", empty, "GetEmptyStringAsync returns an empty string");

        var longString = await WithTimeout(worker.GetLongStringAsync(100), DefaultAsyncTimeout);
        AssertEqual(100, longString.Length, "GetLongStringAsync(100) length");
        AssertEqual(new string('A', 100), longString, "GetLongStringAsync(100) content");
    }

    public async Task TestAsyncStaticString()
    {
        var result = await WithTimeout(AsyncStringWorker.GetStaticStringAsync(), DefaultAsyncTimeout);
        AssertEqual("Static async string", result, "GetStaticStringAsync");
    }

    public async Task TestAsyncGetStringArray()
    {
        var worker = new AsyncArrayWorker("arr");
        var populated = await WithTimeout(worker.GetStringArrayAsync(), DefaultAsyncTimeout);
        AssertEqual(3, populated.Count, "GetStringArrayAsync count");
        AssertEqual("arr-first", populated[0].ToString(), "GetStringArrayAsync first element");
        AssertEqual("arr-second", populated[1].ToString(), "GetStringArrayAsync second element");
        AssertEqual("arr-third", populated[2].ToString(), "GetStringArrayAsync third element");

        var empty = await WithTimeout(worker.GetEmptyArrayAsync(), DefaultAsyncTimeout);
        AssertEqual(0, empty.Count, "GetEmptyArrayAsync count");

        var single = await WithTimeout(worker.GetSingleElementArrayAsync(), DefaultAsyncTimeout);
        AssertEqual(1, single.Count, "GetSingleElementArrayAsync count");
        AssertEqual("single", single[0].ToString(), "GetSingleElementArrayAsync only element");

        var unicode = await WithTimeout(worker.GetUnicodeArrayAsync(), DefaultAsyncTimeout);
        AssertEqual(4, unicode.Count, "GetUnicodeArrayAsync count");
        AssertEqual("Hello", unicode[0].ToString(), "GetUnicodeArrayAsync first element");
        AssertEqual("こんにちは", unicode[1].ToString(), "GetUnicodeArrayAsync second element");
        AssertEqual("안녕하세요", unicode[2].ToString(), "GetUnicodeArrayAsync third element");
        AssertEqual("🎉", unicode[3].ToString(), "GetUnicodeArrayAsync fourth element");
    }

    public async Task TestAsyncGetIntArray()
    {
        var worker = new AsyncArrayWorker("ints");
        var result = await WithTimeout(worker.GetIntArrayAsync(5), DefaultAsyncTimeout);
        AssertEqual(5, result.Count, "GetIntArrayAsync(5) count");
        for (int i = 0; i < 5; i++)
        {
            AssertEqual(i, result[i], $"GetIntArrayAsync(5) element {i}");
        }
    }

    public async Task TestAsyncStaticArray()
    {
        var result = await WithTimeout(AsyncArrayWorker.GetStaticArrayAsync(), DefaultAsyncTimeout);
        AssertEqual(3, result.Count, "GetStaticArrayAsync count");
        AssertEqual("static", result[0].ToString(), "GetStaticArrayAsync first element");
        AssertEqual("array", result[1].ToString(), "GetStaticArrayAsync second element");
        AssertEqual("result", result[2].ToString(), "GetStaticArrayAsync third element");
    }
}
