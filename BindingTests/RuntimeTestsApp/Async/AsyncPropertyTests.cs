// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;
using Swift.Runtime;

namespace RuntimeTestsApp.Async;

/// <summary>
/// Tests for async property getters emitted as Task-returning C# methods.
/// AsyncConfig (struct) and AsyncDataSource (class) both have async computed properties
/// that the generator routes through the method pipeline as GetXxxAsync() methods.
/// </summary>
public class AsyncPropertyTests : TestBase
{
    public AsyncPropertyTests(TestResults results) : base(results) { }

    public async Task TestAsyncConfigLabel()
    {
        var config = new AsyncConfig(name: "TestLabel");
        var label = await WithTimeout(config.GetAsyncLabelAsync(), DefaultAsyncTimeout);
        AssertTrue(label.Contains("TestLabel"), $"GetAsyncLabelAsync should contain 'TestLabel', got '{label}'");

        var shortConfig = new AsyncConfig(name: "ABC");
        var length = await WithTimeout(shortConfig.GetAsyncNameLengthAsync(), DefaultAsyncTimeout);
        AssertEqual(3, length, "GetAsyncNameLengthAsync for ABC");
    }

    public async Task TestAsyncDataSourceItemCount()
    {
        var source = new AsyncDataSource(identifier: "Item123");
        var count = await WithTimeout(source.GetAsyncItemCountAsync(), DefaultAsyncTimeout);
        AssertEqual(14, count, "GetAsyncItemCountAsync for Item123 is twice its length");

        var summarySource = new AsyncDataSource(identifier: "MySource");
        var summary = await WithTimeout(summarySource.GetAsyncSummaryAsync(), DefaultAsyncTimeout);
        AssertTrue(summary.Contains("MySource"), $"GetAsyncSummaryAsync should contain 'MySource', got '{summary}'");
    }

    #region `get async throws` — top-level, nested type, and extension scope

    // These are the shapes where accessor async-ness is most easily lost. Async-ness is inferred
    // from two oracles (a `{getter}Tu`/`{getter}TjTu` sibling symbol in the .tbd, and the
    // .swiftinterface's literal `get async`), so a shape either oracle renders differently is
    // where a mis-detection lands. Reaching these members through the Task-returning projection
    // at all is the assertion that matters: had the getter been read as synchronous, the emitted
    // member would be a plain property backed by a `ref SwiftError` CallConvSwift P/Invoke aimed
    // at an async entry point — the same call, through the wrong ABI.
    //
    // What these tests pin is that end state, with BOTH oracles live: this build has a real .tbd
    // and a real .swiftinterface, so a fact that went missing or came back under the wrong key
    // would still leave the TBD probe answering, and these would stay green. Isolating one oracle
    // from the other is the unit tests' job (AsyncAccessorOracleTests drives an empty TBD symbol
    // set); what only a runtime leg can show is that the projected member actually works.

    public async Task TestAsyncThrowsGetterReturnsValue()
    {
        var analyzer = new AsyncImageAnalyzer(shouldFail: false);
        var label = await WithTimeout(analyzer.GetAnalyzedLabelAsync(), DefaultAsyncTimeout);
        AssertEqual("analyzed", label, "GetAnalyzedLabelAsync with shouldFail false");

        var failingAnalyzer = new AsyncImageAnalyzer(shouldFail: true);
        try
        {
            await WithTimeout(failingAnalyzer.GetAnalyzedLabelAsync(), DefaultAsyncTimeout);
            throw new AssertionException("GetAnalyzedLabelAsync with shouldFail true should throw SwiftException");
        }
        catch (SwiftException ex)
        {
            AssertTrue(ex.Message.Contains("unavailable"),
                $"Failing GetAnalyzedLabelAsync should report 'unavailable', got '{ex.Message}'");
        }
    }

    public async Task TestNestedTypeAsyncThrowsGetterReturnsValue()
    {
        // MakeRegion supplies the nested receiver independently of nested initializer emission.
        var analyzer = new AsyncImageAnalyzer(shouldFail: false);
        var region = analyzer.MakeRegion(failing: false);
        var pixels = await WithTimeout(region.GetPixelsAsync(), DefaultAsyncTimeout);
        AssertEqual(42, pixels, "Region.GetPixelsAsync with failing false");

        var failingRegion = analyzer.MakeRegion(failing: true);
        try
        {
            await WithTimeout(failingRegion.GetPixelsAsync(), DefaultAsyncTimeout);
            throw new AssertionException("Region.GetPixelsAsync with failing true should throw SwiftException");
        }
        catch (SwiftException ex)
        {
            AssertTrue(ex.Message.Contains("unavailable"),
                $"Failing Region.GetPixelsAsync should report 'unavailable', got '{ex.Message}'");
        }
    }

    public async Task TestExtensionDeclaredAsyncGetter()
    {
        // Declared in `extension AsyncConfig`, not in the type body — an extension member reaches
        // emission by a different route than a type-body one, and must still project as async.
        var config = new AsyncConfig(name: "Ext");
        var label = await WithTimeout(config.GetAsyncExtensionLabelAsync(), DefaultAsyncTimeout);
        AssertTrue(label.Contains("Ext"), $"Extension async label should contain 'Ext', got '{label}'");
        TestLogger.Info($"AsyncConfig.GetAsyncExtensionLabelAsync() = '{label}'");
    }

    #endregion

    #region Synchronous `get throws` control

    // The synchronous throwing getter must return a value on success and propagate its Swift
    // error on failure. Together these cases distinguish the sync accessor from the Task-returning
    // async accessors above and exercise both outcomes of the wrapper's error-out parameter.

    public void TestSyncThrowingGetterReturnsValue()
    {
        var box = new ThrowingGetterBox(value: 7, shouldFail: false);
        AssertEqual(7, box.CheckedValue, "A non-failing `get throws` should return its value");
    }

    public void TestSyncThrowingGetterPropagatesError()
    {
        var box = new ThrowingGetterBox(value: 7, shouldFail: true);
        try
        {
            _ = box.CheckedValue;
            throw new AssertionException("Expected SwiftException from a failing `get throws`");
        }
        catch (SwiftException ex)
        {
            AssertTrue(ex.Message.Contains("unavailable"),
                $"Expected the Swift error case name in the message, got: {ex.Message}");
            TestLogger.Info($"ThrowingGetterBox.CheckedValue threw: {ex.Message}");
        }
    }

    #endregion
}
