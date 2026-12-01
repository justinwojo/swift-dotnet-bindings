// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using System;
using System.IO;
using System.Linq;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// The generator's own cdecl ABI parity check (<see cref="CdeclAbiParityCheck"/>): a generated
/// P/Invoke that disagrees with the <c>@_cdecl</c> it calls withdraws its member, or fails the module
/// when nothing can be withdrawn; and the end-of-generation scan and the report scan the repository
/// gates fail on. The verdict itself is pinned in <see cref="CdeclAbiParityTests"/>.
/// </summary>
public class CdeclAbiParityCheckTests
{
    private const string Entry = "SBW_M_Sink_dumpContent";

    private static readonly DeclId Method = DeclId.Create("M", "Sink", BindingItemKind.Method, "dumpContent", ["format", "limit"], ["M.Format", "Swift.Int32"]);

    // The Swift wrapper of a specialized method takes the specialized argument; the C# call omitted
    // it, so its second argument lands in the register Swift reads the format from.
    private const string Wrapper = $$"""
        @_cdecl("{{Entry}}")
        public func _sbw_dump(_ self: Swift.UnsafeRawPointer, _ format: Swift.UnsafeRawPointer, _ limit: Swift.Int32) -> Swift.Int32 {
            return 0
        }

        @_cdecl("SBW_M_Sink_count")
        public func _sbw_count(_ self: Swift.UnsafeRawPointer) -> Swift.Int {
            return 0
        }
        """;

    private const string Mismatched = $$"""
        internal static unsafe partial class Native
        {
            [global::System.Runtime.InteropServices.LibraryImport("M.framework/M", EntryPoint = "{{Entry}}")]
            internal static partial int Dump(global::System.IntPtr self, int limit);

            [global::System.Runtime.InteropServices.LibraryImport("M.framework/M", EntryPoint = "SBW_M_Sink_count")]
            internal static partial nint Count(global::System.IntPtr self);
        }
        """;

    private const string Agreeing = $$"""
        internal static unsafe partial class Native
        {
            [global::System.Runtime.InteropServices.LibraryImport("M.framework/M", EntryPoint = "{{Entry}}")]
            internal static partial int Dump(global::System.IntPtr self, global::System.IntPtr format, int limit);

            [global::System.Runtime.InteropServices.LibraryImport("M.framework/M", EntryPoint = "SBW_M_Sink_count")]
            internal static partial nint Count(global::System.IntPtr self);
        }
        """;

    private static ArtifactId? OwnedBy(string symbol) =>
        symbol == Entry ? ArtifactId.Create(Method, ArtifactRole.PInvoke) : null;

    // ---------------------------------------------------------------- Finding mismatches

    [Fact]
    public void MismatchedPair_IsFound_AndItsReasonNamesBothSignatures()
    {
        var group = Assert.Single(CdeclAbiParityCheck.FindMismatches(Mismatched, Wrapper));

        Assert.Equal(Entry, group.Key);
        var reason = CdeclAbiParityCheck.Describe(group);
        Assert.StartsWith(CdeclAbiParityCheck.Code, reason);
        Assert.Contains("C# declares SBW_M_Sink_dumpContent(global::System.IntPtr: int64, int: int32) -> int: int32", reason);
        Assert.Contains("Swift declares SBW_M_Sink_dumpContent(Swift.UnsafeRawPointer: int64, Swift.UnsafeRawPointer: int64, Swift.Int32: int32)", reason);
    }

    [Fact]
    public void AgreeingPairs_AreNotMismatches()
    {
        Assert.Empty(CdeclAbiParityCheck.FindMismatches(Agreeing, Wrapper));
    }

    [Fact]
    public void PairsMatchByEntryPoint_WhateverLibraryTheImportNames()
    {
        // The wrapper names no library; an import spelling one any way must still be held to it.
        var renamed = Mismatched.Replace("M.framework/M", "SomethingElse", StringComparison.Ordinal);

        Assert.Equal(Entry, Assert.Single(CdeclAbiParityCheck.FindMismatches(renamed, Wrapper)).Key);
    }

    [Fact]
    public void AnEntryPointDefinedTwice_HoldsEachImportToTheDefinitionItAgreesWith()
    {
        // A symbol named after a class, not its module, defined by each of two co-emitted modules.
        const string setter = "SBW_Theme_set_accent";
        var swift = $$"""
            @_cdecl("{{setter}}")
            public func _a(_ r: Swift.Double, _ g: Swift.Double, _ b: Swift.Double, _ a: Swift.Double) { }

            @_cdecl("{{setter}}")
            public func _b(_ name: Swift.UnsafeRawPointer, _ size: Swift.Double) { }
            """;
        string Import(string parameters) => $$"""
            [global::System.Runtime.InteropServices.LibraryImport("Lib", EntryPoint = "{{setter}}")]
            internal static partial void Set({{parameters}});
            """;

        Assert.Empty(CdeclAbiParityCheck.FindMismatches(
            Import("double r, double g, double b, double a") + Import("global::System.IntPtr name, double size"), swift));
        // An import that agrees with neither is still a mismatch.
        Assert.Equal(setter, Assert.Single(CdeclAbiParityCheck.FindMismatches(Import("int value"), swift)).Key);
    }

    [Fact]
    public void ACommentedOutExport_IsNotADefinition()
    {
        // The commented-out export agrees with the import; were it read as a definition, the import
        // would agree with one definition of its entry point and its mismatch with the live one would
        // be cleared.
        var swift = "    // @_cdecl(\"" + Entry + "\") public func _old(_ self: Swift.UnsafeRawPointer, _ limit: Swift.Int32) -> Swift.Int32 { 0 }\n" + Wrapper;

        Assert.Equal(Entry, Assert.Single(CdeclAbiParityCheck.FindMismatches(Mismatched, swift)).Key);
    }

    [Fact]
    public void ADoubleSlashInsideAStringBeforeTheAttribute_IsNotAComment()
    {
        var swift = Wrapper.Replace(
            "@_cdecl(\"" + Entry + "\")",
            "@available(*, deprecated, message: \"see https://example.com/\\\"a\\\"\") @_cdecl(\"" + Entry + "\")",
            StringComparison.Ordinal);

        Assert.Equal(Entry, Assert.Single(CdeclAbiParityCheck.FindMismatches(Mismatched, swift)).Key);
    }

    [Fact]
    public void NoWrapper_NothingToCheck()
    {
        Assert.Empty(CdeclAbiParityCheck.FindMismatches(Mismatched, ""));
    }

    // ---------------------------------------------------------------- Withdrawing

    [Fact]
    public void Mismatch_WithdrawsTheOwningMemberAndAbandonsTheAttempt()
    {
        var poison = new EmitterPoisonList();
        using var attempt = EmissionAttempt.Begin(poison);

        Assert.Throws<EmissionAttemptAbandoned>(() => CdeclAbiParityCheck.WithdrawOrFail(
            "M", Mismatched, Wrapper, OwnedBy, Array.Empty<AbiCallPlan>(), NullLogger.Instance));

        Assert.True(attempt.Abandoned);
        Assert.True(EmissionAttempt.IsDenied(Method));
        var fault = Assert.Single(poison.Faults);
        Assert.Equal(EmitterFaultOrigin.AbiRecoveryWithdrawal, fault.Origin);
        Assert.Equal(RecoveryScope.LeafApi, fault.Scope);
        Assert.Contains(CdeclAbiParityCheck.Code, fault.Details);
        Assert.Contains("C# declares", fault.Details);
        Assert.Contains("Swift declares", fault.Details);
    }

    [Fact]
    public void Mismatch_WithNoRegisteredSymbolOwner_FallsBackToTheCallPlansOwner()
    {
        var poison = new EmitterPoisonList();
        using var attempt = EmissionAttempt.Begin(poison);

        Assert.Throws<EmissionAttemptAbandoned>(() => CdeclAbiParityCheck.WithdrawOrFail(
            "M", Mismatched, Wrapper, _ => null, [CallPlan(ArtifactId.Create(Method, ArtifactRole.PInvoke))], NullLogger.Instance));

        Assert.True(EmissionAttempt.IsDenied(Method));
    }

    [Fact]
    public void NoMismatch_ReturnsWithoutTouchingTheAttempt()
    {
        var poison = new EmitterPoisonList();
        using var attempt = EmissionAttempt.Begin(poison);

        CdeclAbiParityCheck.WithdrawOrFail("M", Agreeing, Wrapper, OwnedBy, Array.Empty<AbiCallPlan>(), NullLogger.Instance);

        Assert.False(attempt.Abandoned);
        Assert.True(poison.IsEmpty);
    }

    // ---------------------------------------------------------------- Failing closed

    [Fact]
    public void Mismatch_OutsideContainment_FailsTheModuleClosed()
    {
        Assert.Null(EmissionAttempt.Current);

        var thrown = Assert.Throws<CdeclAbiParityException>(() => CdeclAbiParityCheck.WithdrawOrFail(
            "M", Mismatched, Wrapper, OwnedBy, Array.Empty<AbiCallPlan>(), NullLogger.Instance));

        Assert.Contains(CdeclAbiParityCheck.Code, thrown.Message);
        Assert.Contains(Entry, thrown.Message);
    }

    [Fact]
    public void Mismatch_NoMemberOwns_FailsTheModuleClosed()
    {
        var poison = new EmitterPoisonList();
        using var attempt = EmissionAttempt.Begin(poison);

        var thrown = Assert.Throws<CdeclAbiParityException>(() => CdeclAbiParityCheck.WithdrawOrFail(
            "M", Mismatched, Wrapper, _ => null, Array.Empty<AbiCallPlan>(), NullLogger.Instance));

        Assert.Contains("no member is recorded as owning", thrown.Message);
        Assert.True(poison.IsEmpty);
    }

    [Fact]
    public void Mismatch_OwnedByWhatCannotBeWithdrawnAlone_FailsTheModuleClosed()
    {
        var initializer = ArtifactId.Create(DeclId.Create("M", "", BindingItemKind.Module, "M"), ArtifactRole.ModuleInitializer);
        var poison = new EmitterPoisonList();
        using var attempt = EmissionAttempt.Begin(poison);

        var thrown = Assert.Throws<CdeclAbiParityException>(() => CdeclAbiParityCheck.WithdrawOrFail(
            "M", Mismatched, Wrapper, _ => initializer, Array.Empty<AbiCallPlan>(), NullLogger.Instance));

        Assert.Contains("is not a member that can be withdrawn alone", thrown.Message);
        Assert.True(poison.IsEmpty);
    }

    [Fact]
    public void MismatchThatOutlivesItsMembersWithdrawal_FailsTheModuleClosed()
    {
        // Denied in an earlier attempt, yet the call is still emitted: withdrawing again would loop.
        var poison = new EmitterPoisonList();
        poison.Record(EmitterFaultRecord.ForRecoveryWithdrawal(Method, RecoveryScope.LeafApi, "earlier", origin: EmitterFaultOrigin.AbiRecoveryWithdrawal));
        using var attempt = EmissionAttempt.Begin(poison);

        var thrown = Assert.Throws<CdeclAbiParityException>(() => CdeclAbiParityCheck.WithdrawOrFail(
            "M", Mismatched, Wrapper, OwnedBy, Array.Empty<AbiCallPlan>(), NullLogger.Instance));

        Assert.Contains("already withdrawn", thrown.Message);
    }

    // ---------------------------------------------------------------- Directory and report scans

    [Fact]
    public void FindInDirectory_FindsAMismatchAcrossFiles_AndIgnoresBuildProducts()
    {
        var dir = Directory.CreateTempSubdirectory("cdecl-parity-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(dir, "M.Wrapper.swift"), Wrapper);
            File.WriteAllText(Path.Combine(dir, "M.cs"), Agreeing);
            Assert.Empty(CdeclAbiParityCheck.FindInDirectory(dir, NullLogger.Instance));

            // A stale copy under obj/ is not output.
            Directory.CreateDirectory(Path.Combine(dir, "obj"));
            File.WriteAllText(Path.Combine(dir, "obj", "Stale.cs"), Mismatched);
            Assert.Empty(CdeclAbiParityCheck.FindInDirectory(dir, NullLogger.Instance));

            Directory.CreateDirectory(Path.Combine(dir, "dep-swift"));
            File.WriteAllText(Path.Combine(dir, "dep-swift", "Bridge.cs"), Mismatched.Replace("Native", "Bridge", StringComparison.Ordinal));
            Assert.Equal(Entry, Assert.Single(CdeclAbiParityCheck.FindInDirectory(dir, NullLogger.Instance)).Key);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void FindReportedWithdrawals_NamesEachRowCarryingTheCode()
    {
        var dir = Directory.CreateTempSubdirectory("cdecl-parity-").FullName;
        try
        {
            var report = $$"""
                {
                  "Module": "M",
                  "Skipped": [
                    { "Kind": "Method", "Name": "dumpContent", "ContainingType": "Sink", "Reason": "EmitterFault",
                      "Details": "Withdrawn by ABI validation: {{CdeclAbiParityCheck.Code}}: its C# P/Invoke and the Swift @_cdecl it calls disagree" },
                    { "Kind": "Method", "Name": "other", "Reason": "EmitterFault", "Details": "Withdrawn by wrapper verify-recover: x" },
                    { "Kind": "Method", "Name": "named", "Reason": "ProtocolExtensionMember", "Details": "extension of {{CdeclAbiParityCheck.Code}}Protocol: unsupported" }
                  ]
                }
                """;
            File.WriteAllText(Path.Combine(dir, "binding-report.json"), report.Replace("dumpContent", "clean", StringComparison.Ordinal)
                .Replace(CdeclAbiParityCheck.Code, "SWIFTBIND000", StringComparison.Ordinal));
            Assert.Empty(CdeclAbiParity.FindReportedWithdrawals(dir));

            File.WriteAllText(Path.Combine(dir, "binding-report.json"), report);
            var line = Assert.Single(CdeclAbiParity.FindReportedWithdrawals(dir));
            Assert.Contains("Sink.dumpContent", line);
            Assert.Contains(CdeclAbiParityCheck.Code, line);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private static AbiCallPlan CallPlan(ArtifactId? owner) => new()
    {
        MethodName = "Dump",
        EntryPoint = Entry,
        Library = "M.framework/M",
        CallingConvention = PInvokeCallingConvention.Cdecl,
        ReturnCarrier = "int",
        ParameterCarriers = ["System.IntPtr", "int"],
        Owner = owner,
    };
}
