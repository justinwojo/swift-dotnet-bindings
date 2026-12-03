// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using BindingsGeneration.Demangling;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json;
using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// Facts a function's ABI descriptor states for itself: its introduced versions, read when the
/// interface facts hold no availability record for it (an overload whose parameter types the ABI
/// cannot spell back, such as <c>some Collection&lt;some P&gt;</c>), and whether it is
/// <c>rethrows</c>.
/// </summary>
public class MethodDescriptorFactsIngestionTests
{
    private const int AbiFormatVersion = 8; // mirrors SwiftABIParser.ExpectedAbiFormatVersion (internal)

    [Fact]
    public void ParseModule_NoInterfaceRecord_TakesTheDescriptorsIntroducedVersions()
    {
        var function = VoidFunction("list", "$s10TestModule4listyyF");
        function.intro_iOS = "16.0";
        function.intro_Macosx = "13.0";
        function.DeclAttributes = new[] { "Available" };

        var method = ParseSingleFunction(SwiftInterfaceFacts.Empty, function);

        Assert.Equal(
            new[] { "iOS 16.0", "macOS 13.0" },
            method.AvailabilityAnnotations!
                .Select(a => $"{a.Platform} {a.IntroducedVersion}")
                .OrderBy(s => s, StringComparer.Ordinal));
    }

    [Fact]
    public void ParseModule_AnInterfaceRecord_WinsOverTheDescriptor()
    {
        // The interface record also carries what the descriptor cannot (a deprecation), so the
        // descriptor is read only when there is no record.
        var function = VoidFunction("list", "$s10TestModule4listyyF");
        function.intro_iOS = "16.0";
        function.DeclAttributes = new[] { "Available" };
        var facts = SwiftInterfaceFacts.Empty with
        {
            AvailabilityAnnotations = new Dictionary<string, List<AvailabilityAnnotation>>
            {
                ["list()"] = new()
                {
                    new(Platform: "iOS", IntroducedVersion: "17.0", DeprecatedVersion: "18.0",
                        ObsoletedVersion: null, IsUnconditionallyDeprecated: false,
                        IsUnconditionallyUnavailable: false, Message: null, Renamed: null),
                },
            },
        };

        var method = ParseSingleFunction(facts, function);

        var annotation = Assert.Single(method.AvailabilityAnnotations!);
        Assert.Equal("17.0", annotation.IntroducedVersion);
        Assert.Equal("18.0", annotation.DeprecatedVersion);
    }

    [Fact]
    public void ParseModule_NoIntroducedVersionAnywhere_LeavesAvailabilityUnset()
    {
        var method = ParseSingleFunction(SwiftInterfaceFacts.Empty, VoidFunction("list", "$s10TestModule4listyyF"));

        Assert.True(method.AvailabilityAnnotations is not { Count: > 0 });
    }

    [Theory]
    [InlineData(new[] { "Rethrows" }, true)]
    [InlineData(new string[0], false)]
    public void ParseModule_RethrowsAttribute_MarksTheMethodRethrows(string[] attributes, bool expected)
    {
        var function = VoidFunction("write", "$s10TestModule5writeyyKF");
        function.throwing = true;
        function.DeclAttributes = attributes;

        var method = ParseSingleFunction(SwiftInterfaceFacts.Empty, function);

        Assert.True(method.Throws);
        Assert.Equal(expected, method.IsRethrows);
    }

    #region Harness

    private static MethodDecl ParseSingleFunction(SwiftInterfaceFacts facts, Node function)
    {
        var root = new ABIRootNode
        {
            ABIRoot = new RootNode
            {
                Kind = "Root",
                Name = "Root",
                PrintedName = "Root",
                json_format_version = AbiFormatVersion,
                Children = new[] { function },
            },
        };

        var filePath = Path.GetTempFileName();
        try
        {
            File.WriteAllText(filePath, JsonConvert.SerializeObject(root));
            var parser = new SwiftABIParser(filePath, new TypeDatabase(), CreateEmptyDemanglingResults(),
                NullLogger.Instance, facts);
            return Assert.Single(parser.ParseModule().ModuleDecl.Methods);
        }
        finally
        {
            File.Delete(filePath);
        }
    }

    private static DemanglingResults CreateEmptyDemanglingResults()
    {
        var ctor = typeof(DemanglingResults).GetConstructor(
            BindingFlags.NonPublic | BindingFlags.Instance,
            binder: null,
            new[] { typeof(IReduction[]), typeof(HashSet<string>) },
            modifiers: null)!;

        return (DemanglingResults)ctor.Invoke(new object?[] { Array.Empty<IReduction>(), null });
    }

    /// <summary>A module-level <c>func name()</c> returning <c>Void</c>.</summary>
    private static Node VoidFunction(string name, string mangledName) => new()
    {
        Kind = "Function",
        DeclKind = "Func",
        Name = name,
        MangledName = mangledName,
        PrintedName = $"{name}()",
        ModuleName = "TestModule",
        usr = null,
        isExternal = null,
        DeclAttributes = Array.Empty<string>(),
        @static = false,
        IsInternal = false,
        GenericSig = null,
        sugared_genericSig = null,
        throwing = false,
        AccessorKind = null,
        EnumRawTypeName = null,
        paramValueOwnership = null,
        hasDefaultArg = null,
        Children = new[] { VoidType() },
        Conformances = Array.Empty<Node>(),
        Accessors = Array.Empty<Node>(),
    };

    private static Node VoidType() => new()
    {
        Kind = "TypeNominal",
        DeclKind = "",
        Name = "Void",
        MangledName = "$s",
        PrintedName = "()",
        ModuleName = "Swift",
        usr = null,
        isExternal = null,
        DeclAttributes = Array.Empty<string>(),
        @static = false,
        IsInternal = false,
        GenericSig = null,
        sugared_genericSig = null,
        throwing = false,
        AccessorKind = null,
        EnumRawTypeName = null,
        paramValueOwnership = null,
        hasDefaultArg = null,
        Children = Array.Empty<Node>(),
        Conformances = Array.Empty<Node>(),
        Accessors = Array.Empty<Node>(),
    };

    #endregion
}
