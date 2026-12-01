// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Generics;

/// <summary>
/// Runtime gate for a concrete specialization whose opaque <c>some P</c> parameter is itself
/// defaulted (<c>format: some CsmDumpFormat = .debug()</c>). Each specialization's Swift wrapper
/// receives the conformer as an argument; a C# call that dropped it as "defaulted" handed the
/// wrapper one argument fewer than it reads, so Swift took the receiver for the format and garbage
/// for the receiver. Every call here records what Swift actually received, so a dropped or
/// misplaced argument fails on the recorded tag, header flag or limit, not only on a crash.
/// </summary>
public class CsmDefaultedOpaqueParameterTests : TestBase
{
    public CsmDefaultedOpaqueParameterTests(TestResults results) : base(results) { }

    private const int DebugTag = 1;
    private const int JsonTag = 2;
    private const int DefaultLimit = 10;

    public void TestDumpContent_DebugSpecialization_PassesTheFormatSwiftSees()
    {
        using var sink = new CsmDumpSink();
        using var format = new CsmDebugDumpFormat(showsHeader: true);

        var result = sink.DumpContent(format);

        AssertEqual(DebugTag * 1000 + DefaultLimit, result, "DumpContent(debug) result");
        AssertEqual(DebugTag, sink.LastFormatTag, "format tag Swift received");
        AssertTrue(sink.LastShowsHeader, "the header flag of the format passed, not the default's");
        AssertEqual(DefaultLimit, sink.LastLimit, "limit left to its Swift default");
    }

    public void TestDumpContent_JsonSpecialization_PassesTheFormatSwiftSees()
    {
        using var sink = new CsmDumpSink();
        using var format = new CsmJsonDumpFormat(indent: 4);

        var result = sink.DumpContent(format);

        AssertEqual(JsonTag * 1000 + DefaultLimit, result, "DumpContent(json) result");
        AssertEqual(JsonTag, sink.LastFormatTag, "format tag Swift received");
        AssertFalse(sink.LastShowsHeader, "json format shows no header");
        AssertEqual(DefaultLimit, sink.LastLimit, "limit left to its Swift default");
    }

    public void TestDumpContent_WithoutTheFormat_SwiftFillsItsDefault()
    {
        using var sink = new CsmDumpSink();

        var result = sink.DumpContent();

        AssertEqual(DebugTag * 1000 + DefaultLimit, result, "DumpContent() result");
        AssertEqual(DebugTag, sink.LastFormatTag, "Swift's default format is the debug one");
        AssertFalse(sink.LastShowsHeader, "Swift's default debug format shows no header");
        AssertEqual(DefaultLimit, sink.LastLimit, "limit left to its Swift default");
    }

    public void TestDumpRows_EachSpecialization_PassesTheLeadingArgumentAndTheFormat()
    {
        using var sink = new CsmDumpSink();
        using var debug = new CsmDebugDumpFormat(showsHeader: true);
        using var json = new CsmJsonDumpFormat(indent: 2);

        AssertEqual(DebugTag * 1000 + 7, sink.DumpRows(7, debug), "DumpRows(7, debug) result");
        AssertEqual(DebugTag, sink.LastFormatTag, "debug format tag Swift received");
        AssertTrue(sink.LastShowsHeader, "the header flag of the debug format passed");
        AssertEqual(7, sink.LastLimit, "leading argument Swift received with the debug format");

        AssertEqual(JsonTag * 1000 + 9, sink.DumpRows(9, json), "DumpRows(9, json) result");
        AssertEqual(JsonTag, sink.LastFormatTag, "json format tag Swift received");
        AssertEqual(9, sink.LastLimit, "leading argument Swift received with the json format");
    }

    public void TestDumpRows_WithoutTheFormat_SwiftFillsItsDefault()
    {
        using var sink = new CsmDumpSink();
        using var json = new CsmJsonDumpFormat(indent: 2);
        sink.DumpRows(1, json); // leave a non-default format recorded first

        AssertEqual(DebugTag * 1000 + 5, sink.DumpRows(5), "DumpRows(5) result");
        AssertEqual(DebugTag, sink.LastFormatTag, "Swift's default format is the debug one");
        AssertFalse(sink.LastShowsHeader, "Swift's default debug format shows no header");
        AssertEqual(5, sink.LastLimit, "leading argument Swift received");
    }
}
