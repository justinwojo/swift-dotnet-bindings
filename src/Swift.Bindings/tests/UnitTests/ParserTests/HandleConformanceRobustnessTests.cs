// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using BindingsGeneration.Demangling;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// Regression tests for HandleConformance demangler robustness.
///
/// A conformance's protocol mangled name may use a substitution the demangler does not
/// recognize (the `Sc*` concurrency family once was; `$sScz` stands in for one here, since
/// `z` is not in that table). Before the fix, an exception in the demangler
/// would propagate up through CreateStructDecl's `node.Conformances.Select(...)` and kill
/// the entire enclosing TypeDecl via HandleNode's catch-all — silently dropping nested
/// types like `Transaction.Transactions` from real StoreKit bindings.
///
/// The fix wraps the demangler call in a try/catch and falls back to a printedName-derived
/// protocol identity. These tests verify that an unparseable conformance MangledName does
/// not drop the parent or nested type.
/// </summary>
public class HandleConformanceRobustnessTests
{
    [Fact]
    public void ParseModule_MultipleConformances_OneUnparseable_OthersStillCarried()
    {
        var node = CreateNode(kind: "TypeDecl", declKind: "Class", name: "Outer",
            mangledName: "$s10TestModule5OuterCN");
        node.Conformances =
        [
            CreateConformanceNode("AsyncSequence", "$sScz"),
            CreateConformanceNode("Sendable", "$ss8SendableP"),
        ];

        var logger = new CapturingLogger();
        var parsed = ParseModule(logger, node);
        var log = string.Join("\n", logger.Messages);
        Assert.True(parsed.Types.Count == 1, $"Expected 1 enclosing type, got {parsed.Types.Count}. Logs:\n{log}");
        var outer = Assert.IsType<ClassDecl>(parsed.Types[0]);

        Assert.Equal("Outer", outer.Name);
        Assert.Equal(2, outer.Conformances.Count);
        Assert.Contains(outer.Conformances, c => c.Protocol.ModuleQualifiedName == "Swift.AsyncSequence");
        Assert.Contains(outer.Conformances, c => c.Protocol.ModuleQualifiedName == "Swift.Sendable");
        Assert.True(logger.Messages.Any(m => m.Contains("Failed to demangle conformance") && m.Contains("$sScz")),
            $"Expected a demangling warning for '$sScz'. Logs:\n{log}");
    }

    [Fact]
    public void ParseModule_NestedTypeWithUnparseableConformance_NestedTypeStillEmitted()
    {
        // Reproduces the StoreKit Transaction.Transactions case: outer type with a nested
        // type whose conformance MangledName fails to demangle. Before the fix, the
        // exception killed the nested type and the outer type came out missing it.
        var nestedNode = CreateNode(kind: "TypeDecl", declKind: "Class", name: "Transactions",
            mangledName: "$s10TestModule11TransactionC12TransactionsCN");
        nestedNode.Conformances = new[]
        {
            CreateConformanceNode("AsyncSequence", "$sScz"),
        };

        var outerNode = CreateNode(kind: "TypeDecl", declKind: "Class", name: "Transaction",
            mangledName: "$s10TestModule11TransactionCN");
        outerNode.Children = new[] { nestedNode };

        var logger = new CapturingLogger();
        var outer = Assert.IsType<ClassDecl>(Assert.Single(ParseModule(logger, outerNode).Types));
        Assert.Equal("Transaction", outer.Name);

        // The whole point of the regression: the nested type must NOT be silently dropped.
        Assert.True(outer.Types.Count == 1,
            $"Nested type was dropped. Logs:\n{string.Join("\n", logger.Messages)}");
        var nested = Assert.IsType<ClassDecl>(outer.Types.Single());
        Assert.Equal("Transactions", nested.Name);
        Assert.Equal("Swift.AsyncSequence", Assert.Single(nested.Conformances).Protocol.ModuleQualifiedName);
    }

    [Fact]
    public void ParseModule_ProtocolWithUnparseableInheritedProtocol_ProtocolStillEmitted()
    {
        // CreateProtocolDecl has its own demangler call (separate from HandleConformance) for
        // building InheritedProtocols. Before the fix, an unsupported substitution like $sScz
        // would throw, HandleNode's catch-all would swallow it, and the entire ProtocolDecl
        // would be silently dropped. Mirror coverage of the nominal-type fix for the protocol path.
        var protocolNode = CreateNode(kind: "TypeDecl", declKind: "Protocol", name: "MyProtocol",
            mangledName: "$s10TestModule10MyProtocolPN");
        protocolNode.Conformances = new[]
        {
            CreateConformanceNode("AsyncSequence", "$sScz"),
        };

        var logger = new CapturingLogger();
        var module = ParseModule(logger, protocolNode);
        Assert.True(module.Protocols.Count == 1,
            $"Expected protocol to be present. Logs:\n{string.Join("\n", logger.Messages)}");
        var proto = module.Protocols.Single();
        Assert.Equal("MyProtocol", proto.Name);

        // The fallback path must have actually fired in CreateProtocolDecl.
        Assert.Contains(logger.Messages, m =>
            m.Contains("Failed to demangle inherited protocol") && m.Contains("$sScz"));

        // The inherited protocol must still be carried (with the fallback identity).
        Assert.Equal("Swift.AsyncSequence", Assert.Single(proto.InheritedProtocols).Name);
    }

    #region Test Helpers

    private static Node CreateConformanceNode(string protocolName, string mangledName) =>
        CreateNode(kind: "Conformance", name: protocolName, moduleName: "_Concurrency", mangledName: mangledName);

    private static ModuleDecl ParseModule(ILogger logger, Node node)
    {
        var root = new ABIRootNode
        {
            ABIRoot = new RootNode { Kind = "Root", Name = "Root", PrintedName = "Root", Children = [node] }
        };
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, JsonConvert.SerializeObject(root));
            var parser = new SwiftABIParser(path, new TypeDatabase(), CreateEmptyDemanglingResults(),
                logger, SwiftInterfaceFacts.Empty);
            return parser.ParseModule().ModuleDecl;
        }
        finally
        {
            File.Delete(path);
        }
    }

    private sealed class CapturingLogger : ILogger
    {
        public List<string> Messages { get; } = new();
        public IDisposable BeginScope<TState>(TState state) where TState : notnull => NullScope.Instance;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter)
        {
            Messages.Add($"[{logLevel}] {formatter(state, exception)}");
        }

        private sealed class NullScope : IDisposable
        {
            public static NullScope Instance { get; } = new();
            public void Dispose() { }
        }
    }

    private static DemanglingResults CreateEmptyDemanglingResults()
    {
        var ctor = typeof(DemanglingResults).GetConstructor(
            BindingFlags.NonPublic | BindingFlags.Instance,
            binder: null,
            [typeof(IReduction[]), typeof(HashSet<string>)],
            modifiers: null)!;

        return (DemanglingResults)ctor.Invoke([System.Array.Empty<IReduction>(), null]);
    }

    private static Node CreateNode(
        string kind,
        string declKind = "",
        string name = "",
        string moduleName = "TestModule",
        string mangledName = "$s",
        IEnumerable<Node>? children = null)
    {
        return new Node
        {
            Kind = kind,
            DeclKind = declKind,
            Name = name,
            MangledName = mangledName,
            PrintedName = name,
            ModuleName = moduleName,
            DeclAttributes = [],
            @static = false,
            IsInternal = false,
            GenericSig = null,
            sugared_genericSig = null,
            throwing = false,
            AccessorKind = null,
            EnumRawTypeName = null,
            paramValueOwnership = null,
            hasDefaultArg = null,
            Children = children ?? [],
            Conformances = [],
            Accessors = []
        };
    }

    #endregion
}
