// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using BindingsGeneration.Demangling;
using BindingsGeneration.Producers;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// A member's access level is read from the public interface under its owner's full nesting path.
/// Two types that share a leaf name (<c>Sealer.SealedBox</c>, <c>Cipher.Mode.SealedBox</c>) used to
/// share every member key, so the <c>@usableFromInline internal init(combined:)</c> of one withdrew
/// the <c>@inlinable public init(combined:)</c> of both: the received-ciphertext constructor of a
/// sealed box was missing from the binding. The fixture is compiled by swiftc and read the way the
/// generator reads a binary framework: the ABI descriptor through the parser, the interface through
/// the SwiftSyntax facts producer.
/// </summary>
public class NestedMemberAccessTests
{
    private const string Library = """
        public enum Sealer {}
        public enum Cipher {}

        extension Sealer {
            @frozen public struct SealedBox {
                public let combined: [UInt8]
                @inlinable public init<D: Collection>(combined: D) throws where D.Element == UInt8 {
                    self.combined = Array(combined)
                }
            }
        }

        extension Cipher {
            public enum Mode {}
        }

        extension Cipher.Mode {
            public struct SealedBox {
                @usableFromInline internal var storage: [UInt8]
                public var tag: [UInt8] { storage }
                @usableFromInline internal init(combined: [UInt8]) { storage = combined }
                @inlinable public init<D: Collection>(combined: D) throws where D.Element == UInt8 {
                    self.init(combined: Array(combined))
                }
            }
        }

        public struct Ledger {
            public init() {}
            @inlinable internal func audit() -> Int { 1 }
            public func total() -> Int { 2 }
        }
        """;

    private static readonly Lazy<ModuleDecl> _module = new(Build);

    private static ModuleDecl Build()
    {
        var root = Path.Combine(Path.GetTempPath(), $"nested_member_access_{Guid.NewGuid():N}");
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            try { Directory.Delete(root, recursive: true); }
            catch (IOException) { }
        };
        Directory.CreateDirectory(root);
        var source = Path.Combine(root, "SealKit.swift");
        File.WriteAllText(source, Library);
        var module = SwiftLoweringOracle.Compile("SealKit", [source], SwiftOracleTarget.SimulatorArm64, root);
        var interfacePath = Path.Combine(SwiftLoweringOracle.InterfaceDirectory(root), "SealKit.swiftinterface");
        var facts = InterfaceFactsAggregator.CreateDefault(NullLogger.Instance).Aggregate(interfacePath, NullLogger.Instance);
        var parser = new SwiftABIParser(module.AbiJsonPath, new TypeDatabase(), EmptyDemangling(), NullLogger.Instance, facts);
        return parser.ParseModule().ModuleDecl;
    }

    private static DemanglingResults EmptyDemangling()
    {
        var ctor = typeof(DemanglingResults).GetConstructor(
            BindingFlags.NonPublic | BindingFlags.Instance, binder: null,
            [typeof(IReduction[]), typeof(HashSet<string>)], modifiers: null)!;
        return (DemanglingResults)ctor.Invoke([Array.Empty<IReduction>(), null]);
    }

    private static void SkipUnlessToolchain()
    {
        Skip.IfNot(SwiftLoweringOracle.IsAvailable, "xcrun and an iOS simulator SDK are required");
        var parser = SwiftSyntaxInterfaceFactsProducer.TryLocateBinary();
        Skip.IfNot(parser is not null && File.Exists(parser),
            "SwiftInterfaceParser binary not found. Run `nuke compile` (or set SWIFT_INTERFACE_PARSER_PATH).");
    }

    private static TypeDecl Type(params string[] path)
    {
        IEnumerable<TypeDecl> scope = _module.Value.Types;
        TypeDecl? current = null;
        foreach (var name in path)
        {
            current = scope.Single(t => t.Name == name);
            scope = current.Types;
        }
        return current!;
    }

    private static MethodDecl Init(TypeDecl owner, bool generic) =>
        owner.Methods.Single(m => m.IsConstructor && m.Name == "init"
            && m.GenericParameters.Count > 0 == generic);

    [SkippableFact]
    public void PublicInlinableInit_OfANestedType_IsPublic_WhenASiblingLeafSharesItsName()
    {
        SkipUnlessToolchain();
        // The sibling's internal init(combined:) must not reach this type's key.
        var init = Init(Type("Sealer", "SealedBox"), generic: true);
        Assert.False(init.IsModuleInternal, "Sealer.SealedBox.init(combined:) is public in the interface");
    }

    [SkippableFact]
    public void PublicInlinableInit_BesideAUsableFromInlineOverloadOfTheSameName_IsPublic()
    {
        SkipUnlessToolchain();
        var owner = Type("Cipher", "Mode", "SealedBox");
        Assert.False(Init(owner, generic: true).IsModuleInternal,
            "the @inlinable public overload is public in the interface");
        Assert.True(Init(owner, generic: false).IsModuleInternal,
            "the @usableFromInline internal overload stays internal (its ABI node says so)");
        Assert.True(owner.Properties.Single(p => p.Name == "storage").IsModuleInternal,
            "a @usableFromInline internal property stays internal");
        Assert.False(owner.Properties.Single(p => p.Name == "tag").IsModuleInternal);
    }

    [SkippableFact]
    public void InlinableInternalMember_StaysInternal()
    {
        SkipUnlessToolchain();
        // Control: an @inlinable internal member carries the same ABI attribute an @inlinable
        // public one does, so only the interface's internal set withdraws it.
        var ledger = Type("Ledger");
        Assert.True(ledger.Methods.Single(m => m.Name == "audit").IsModuleInternal);
        Assert.False(ledger.Methods.Single(m => m.Name == "total").IsModuleInternal);
    }
}
