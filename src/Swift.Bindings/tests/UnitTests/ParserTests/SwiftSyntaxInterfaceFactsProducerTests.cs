// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BindingsGeneration.Producers;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// Unit coverage for <see cref="SwiftSyntaxInterfaceFactsProducer"/>, the sole
/// interface-facts producer.
/// These tests exercise the SwiftInterfaceParser host binary on hand-written
/// interfaces. Compatible declarations share a parsed input.
/// <para/>
/// SKIP BEHAVIOR: when the host binary isn't built, every test is skipped instead of
/// failing — <c>dotnet test</c> is a no-op in environments without a Swift toolchain.
/// CI runs <c>nuke compile</c> first, which produces the binary; local devs hit a
/// <c>Skip</c> reason telling them how to fix it.
/// </summary>
public class SwiftSyntaxInterfaceFactsProducerTests(SwiftSyntaxInterfaceFactsProducerTests.CompatibleInterfaces interfaces)
    : IClassFixture<SwiftSyntaxInterfaceFactsProducerTests.CompatibleInterfaces>
{
    [SkippableTheory]
    [InlineData(".")]
    [InlineData("::")]
    public void ModuleQualifications_PreserveScopesAndCanonicalFactNames(string separator)
    {
        var binaryPath = ResolveBinaryOrSkip(nameof(ModuleQualifications_PreserveScopesAndCanonicalFactNames));
        // Change module qualifications only. A literal, comment, default expression,
        // and nested type path deliberately contain different punctuation contracts.
        var source = """
            // swift-module-flags: -module-name Kit
            public protocol DependencyProtocol {
              func describe(first: Swift.QUAL.Int32, second: Swift.QUAL.String)
              func load(first: Swift.QUAL.Int32, second: Swift.QUAL.String) throws(Kit.QUAL.Failure) -> Swift.QUAL.Int32
            }
            @frozen public enum DependencyStatus : Swift.QUAL.Int32 {
              case unknown = 10
              case active = 20
              public var label: Swift.QUAL.String { get }
              public func describe(first: Swift.QUAL.Int32, second: Swift.QUAL.String)
            }
            public enum Literal : Swift.QUAL.String {
              case marker = "literal::suffix"
            }
            public struct Outer {
              public struct Inner { }
            }
            extension Kit.QUAL.Outer.Inner : Swift.QUAL.Sendable { }
            extension Kit.QUAL.Outer.Inner {
              // Keep :: in comments as well as literal contents.
              public func combine(first: Swift.QUAL.Int32, /* keep::comment */ second: Swift.QUAL.String = "literal::suffix") -> Swift.QUAL.String
              public func fallback(value: Swift.QUAL.Int32 = Swift.QUAL.Int32.max) -> Swift.QUAL.Int32
              public func raw(value: Swift.QUAL.String = #"raw::marker"#)
              public func pattern(value: Swift.QUAL.String = #/left::right/#)
              public func interpolated(value: Swift.QUAL.String = "\(Swift.QUAL.Int32.max)::suffix")
            }
            extension Kit.QUAL.DependencyProtocol where Self : Swift.QUAL.Sendable {
              public func constrained(value: Swift.QUAL.Int32) -> Swift.QUAL.String
            }
            """.Replace(".QUAL.", separator);
        var path = WriteTempFile(source);
        var privatePath = SwiftSyntaxInterfaceFactsProducer.DerivePrivateSwiftInterfacePath(path)!;
        File.WriteAllText(privatePath,
            $"@_spi(Hidden) extension Kit{separator}Outer.Inner : Swift{separator}Codable {{ }}\n");
        try
        {
            var facts = new SwiftSyntaxInterfaceFactsProducer(binaryPath).Produce(path, NullLogger.Instance).Facts;
            Assert.Equal(new[] { "DependencyProtocol", "DependencyStatus", "Literal", "Outer", "Outer.Inner" },
                facts.PublicTypeNames!.OrderBy(n => n));
            // PublicMemberNames records explicit public/open modifiers. Protocol
            // requirements are implicitly public and have separate signature facts.
            Assert.Contains("DependencyStatus.describe(first:second:)", facts.PublicMemberNames!);
            Assert.Contains("DependencyStatus.label", facts.PublicMemberNames!);
            Assert.Equal("Kit.Failure", facts.TypedThrowsErrors!["DependencyProtocol.load(first:second:)"]);
            Assert.Equal("10", facts.EnumCaseRawValues!["DependencyStatus.unknown"]);
            Assert.Equal("20", facts.EnumCaseRawValues["DependencyStatus.active"]);
            Assert.Equal("literal::suffix", facts.EnumCaseRawValues["Literal.marker"]);
            Assert.Equal(new[] { "first", "second" }, facts.ParameterNames!["DependencyProtocol.describe(first:second:)"]);
            Assert.Contains("Kit.Outer.Inner", facts.MarkerProtocolConformances!["Sendable"]);
            Assert.Contains("Kit.Outer.Inner::Encodable", facts.SpiOnlyConformances!);
            Assert.Contains("Kit.Outer.Inner::Decodable", facts.SpiOnlyConformances!);
            Assert.Equal("\"literal::suffix\"", facts.DefaultParameterValues!["Outer.Inner.combine(first:second:)"][1]);
            Assert.Equal("Swift.Int32.max", facts.DefaultParameterValues["Outer.Inner.fallback(value:)"][0]);
            Assert.Equal("#\"raw::marker\"#", facts.DefaultParameterValues["Outer.Inner.raw(value:)"][0]);
            Assert.Equal("#/left::right/#", facts.DefaultParameterValues["Outer.Inner.pattern(value:)"][0]);
            Assert.Equal("\"\\(Swift.Int32.max)::suffix\"", facts.DefaultParameterValues["Outer.Inner.interpolated(value:)"][0]);
            var candidate = Assert.Single(facts.ExtensionMemberCandidates!, c => c.MethodName == "combine");
            Assert.Equal("Kit.Outer.Inner", candidate.ExtendedTypeName);
            Assert.Equal("combine(first:second:)", candidate.PrintedName);
            Assert.Contains("Swift.Int32", candidate.RawSignature);
            Assert.Contains("\"literal::suffix\"", candidate.RawSignature);
            Assert.Contains("/* keep::comment */", candidate.RawSignature);
            Assert.DoesNotContain("Swift::", candidate.RawSignature);
            var constrained = Assert.Single(facts.ExtensionMemberCandidates!, c => c.MethodName == "constrained");
            Assert.Contains("Self : Swift.Sendable", constrained.WhereConstraints);
            Assert.Contains("Kit.DependencyProtocol", facts.ProtocolExtensionMethods!.Keys);
        }
        finally
        {
            File.Delete(path);
            File.Delete(privatePath);
        }
    }

    [SkippableFact]
    public void NestedModuleSelectors_KeyFactsUnderTheAbiTypePath()
    {
        var binaryPath = ResolveBinaryOrSkip(nameof(NestedModuleSelectors_KeyFactsUnderTheAbiTypePath));
        // Swift 6.4 prints a selector on every component of a nested name, in extension
        // headers, member types and generic arguments alike. ABI JSON spells each of these
        // `Kit.Outer.Inner`; a selector after `.` must not become a path component.
        var source = """
            // swift-module-flags: -module-name Kit
            public struct Outer {
              public struct Inner {
                public struct Deep { }
              }
            }
            extension Kit::Outer.Kit::Inner : Swift::Sendable { }
            extension Kit::Outer.Kit::Inner {
              @available(iOS 16.4, macOS 13.3, tvOS 16.4, watchOS 9.4, *)
              public static var fortnight: Kit::Outer.Kit::Inner { get }
              public func all(values: Swift::Array<Kit::Outer.Kit::Inner.Kit::Deep>, limit: Swift::Int = Swift::Int.Swift::max) -> Swift::Int
            }
            @available(iOS 15.4, macOS 12.3, *)
            extension Kit::Outer.Kit::Inner.Kit::Deep {
              public var summary: Swift::String { get }
            }
            """;
        var path = WriteTempFile(source);
        try
        {
            var facts = new SwiftSyntaxInterfaceFactsProducer(binaryPath).Produce(path, NullLogger.Instance).Facts;
            Assert.Equal(new[] { "Outer", "Outer.Inner", "Outer.Inner.Deep" }, facts.PublicTypeNames!.OrderBy(n => n));
            Assert.DoesNotContain(facts.AvailabilityAnnotations!.Keys, key => key.Contains("Kit.", StringComparison.Ordinal));
            Assert.Contains(facts.AvailabilityAnnotations!["Outer.Inner.fortnight"],
                a => a.Platform == "iOS" && a.IntroducedVersion == "16.4");
            Assert.Contains(facts.AvailabilityAnnotations["Outer.Inner.Deep.summary"],
                a => a.Platform == "iOS" && a.IntroducedVersion == "15.4");
            Assert.Contains("Kit.Outer.Inner", facts.MarkerProtocolConformances!["Sendable"]);
            var all = Assert.Single(facts.ExtensionMemberCandidates!, c => c.MethodName == "all");
            Assert.Equal("Kit.Outer.Inner", all.ExtendedTypeName);
            Assert.Contains("Swift.Array<Kit.Outer.Inner.Deep>", all.RawSignature);
            Assert.Equal("Swift.Int.max", facts.DefaultParameterValues!["Outer.Inner.all(values:limit:)"][1]);
            var summary = Assert.Single(facts.ExtensionMemberCandidates!, c => c.MethodName == "summary");
            Assert.Equal("Kit.Outer.Inner.Deep", summary.ExtendedTypeName);
        }
        finally { File.Delete(path); }
    }

    [SkippableFact]
    public void OpaqueParameterOverloads_AbiKeysFindTheirExtensionFloor()
    {
        var binaryPath = ResolveBinaryOrSkip(nameof(OpaqueParameterOverloads_AbiKeysFindTheirExtensionFloor));
        // Two overloads that differ only in their `some` constraint share a printedName, so each
        // reaches its floor only through its disambiguated key. The ABI descriptor spells both
        // parameters `τ_0_0` and lists the composition's requirements in its own order.
        var source = """
            // swift-module-flags: -module-name Kit
            public protocol FloorP { }
            public protocol FloorQ { }
            public struct Host { }
            @available(iOS 99, macOS 99, tvOS 99, macCatalyst 99, *)
            extension Host {
              public init(wrapping a: some FloorP)
              public init(wrapping b: some (Error & FloorQ))
            }
            """;
        var path = WriteTempFile(source);
        try
        {
            var facts = new SwiftSyntaxInterfaceFactsProducer(binaryPath).Produce(path, NullLogger.Instance).Facts;
            foreach (var genericSig in new[]
            {
                "<τ_0_0 where τ_0_0 : Kit.FloorP>",
                "<τ_0_0 where τ_0_0 : Kit.FloorQ, τ_0_0 : Swift.Error>",
            })
            {
                var node = SwiftABIParserRuntimeTests.MakeAbiFunctionNode("init", "init(wrapping:)", "Kit.Host", "τ_0_0");
                node.GenericSig = genericSig;
                var key = MemberSignatureNormalizer.ComposeKey("Host.init(wrapping:)", SwiftABIParser.ComputeAbiParamSignature(node));
                Assert.True(facts.AvailabilityAnnotations!.TryGetValue(key, out var annotations),
                    $"no availability under '{key}'; keys: {string.Join(", ", facts.AvailabilityAnnotations.Keys.Where(k => k.StartsWith("Host.", StringComparison.Ordinal)))}");
                Assert.Contains(annotations!, a => a.Platform == "iOS" && a.IntroducedVersion == "99");
            }
        }
        finally { File.Delete(path); }
    }

    [SkippableFact]
    public void OpaqueAndExistentialOverloadsOfOneConstraint_KeepTheirOwnFloors()
    {
        var binaryPath = ResolveBinaryOrSkip(nameof(OpaqueAndExistentialOverloadsOfOneConstraint_KeepTheirOwnFloors));
        // `some (Error & FloorQ)` and `any Error & FloorQ` are different parameter types, so the
        // opaque overload's future floor must not reach the always-available existential one.
        var source = """
            // swift-module-flags: -module-name Kit
            public protocol FloorQ { }
            public struct Host {
              public init(wrapping c: any Error & FloorQ)
            }
            @available(iOS 99, macOS 99, tvOS 99, macCatalyst 99, *)
            extension Host {
              public init(wrapping b: some (Error & FloorQ))
            }
            """;
        var path = WriteTempFile(source);
        try
        {
            var facts = new SwiftSyntaxInterfaceFactsProducer(binaryPath).Produce(path, NullLogger.Instance).Facts;
            var keys = string.Join(", ", facts.AvailabilityAnnotations!.Keys.Where(k => k.StartsWith("Host.", StringComparison.Ordinal)));

            var opaque = SwiftABIParserRuntimeTests.MakeAbiFunctionNode("init", "init(wrapping:)", "Kit.Host", "τ_0_0");
            opaque.GenericSig = "<τ_0_0 where τ_0_0 : Kit.FloorQ, τ_0_0 : Swift.Error>";
            var opaqueKey = MemberSignatureNormalizer.ComposeKey("Host.init(wrapping:)", SwiftABIParser.ComputeAbiParamSignature(opaque));
            Assert.True(facts.AvailabilityAnnotations!.TryGetValue(opaqueKey, out var opaqueAnnotations), $"no availability under '{opaqueKey}'; keys: {keys}");
            Assert.Contains(opaqueAnnotations!, a => a.Platform == "iOS" && a.IntroducedVersion == "99");

            var existential = SwiftABIParserRuntimeTests.MakeAbiFunctionNode("init", "init(wrapping:)", "Kit.Host", "any Swift.Error & Kit.FloorQ");
            var existentialKey = MemberSignatureNormalizer.ComposeKey("Host.init(wrapping:)", SwiftABIParser.ComputeAbiParamSignature(existential));
            Assert.NotEqual(opaqueKey, existentialKey);
            Assert.False(facts.AvailabilityAnnotations.TryGetValue(existentialKey, out var existentialAnnotations)
                && existentialAnnotations.Any(a => a.IntroducedVersion == "99"),
                $"the existential overload took the opaque overload's floor under '{existentialKey}'; keys: {keys}");
        }
        finally { File.Delete(path); }
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void OverloadsDifferingOnlyInInOut_KeepTheirOwnFloors(bool floorTheInOutOverload)
    {
        var binaryPath = ResolveBinaryOrSkip(nameof(OverloadsDifferingOnlyInInOut_KeepTheirOwnFloors));
        // `inout String` and `String` normalize to one parameter type. Unmarked, the two
        // initializers would share one key, and with floors that disagree both would lose them:
        // the floored one would bind with no floor at all. The marked key keeps them apart, on
        // the producer (the real walker) and on both consumers (the ABI parser, which reads
        // `paramValueOwnership: InOut`, and the foreign-extension lookup, which reads the clause).
        const string floor = "@available(iOS 99, macOS 99, tvOS 99, macCatalyst 99, *)";
        var source = $$"""
            // swift-module-flags: -module-name Kit
            public struct Host {
              {{(floorTheInOutOverload ? floor : "")}}
              public init(rawValue: inout Swift.String)
              {{(floorTheInOutOverload ? "" : floor)}}
              public init(rawValue: Swift.String)
            }
            """;
        var path = WriteTempFile(source);
        try
        {
            var facts = new SwiftSyntaxInterfaceFactsProducer(binaryPath).Produce(path, NullLogger.Instance).Facts;
            var keys = string.Join(", ", facts.AvailabilityAnnotations!.Keys.Where(k => k.StartsWith("Host.", StringComparison.Ordinal)));

            var inOut = SwiftABIParserRuntimeTests.MakeAbiFunctionNode("init", "init(rawValue:)", "Kit.Host", "Swift.String");
            inOut.Children.ElementAt(1).paramValueOwnership = "InOut";
            var byValue = SwiftABIParserRuntimeTests.MakeAbiFunctionNode("init", "init(rawValue:)", "Kit.Host", "Swift.String");
            var inOutSig = SwiftABIParser.ComputeAbiParamSignature(inOut, markInOut: true);
            var byValueSig = SwiftABIParser.ComputeAbiParamSignature(byValue, markInOut: true);
            Assert.NotEqual(inOutSig, byValueSig);
            Assert.Equal(inOutSig, MemberSignatureNormalizer.BuildAvailabilitySignature(
                MemberSignatureNormalizer.ExtractParamTypesFromSwiftClause("rawValue: inout Swift.String")));
            Assert.Equal(byValueSig, MemberSignatureNormalizer.BuildAvailabilitySignature(
                MemberSignatureNormalizer.ExtractParamTypesFromSwiftClause("rawValue: Swift.String")));

            var flooredKey = MemberSignatureNormalizer.ComposeKey("Host.init(rawValue:)", floorTheInOutOverload ? inOutSig : byValueSig);
            var openKey = MemberSignatureNormalizer.ComposeKey("Host.init(rawValue:)", floorTheInOutOverload ? byValueSig : inOutSig);
            Assert.True(facts.AvailabilityAnnotations!.TryGetValue(flooredKey, out var floored), $"no availability under '{flooredKey}'; keys: {keys}");
            Assert.Contains(floored!, a => a.Platform == "iOS" && a.IntroducedVersion == "99");
            Assert.False(facts.AvailabilityAnnotations.TryGetValue(openKey, out var open) && open.Any(a => a.IntroducedVersion == "99"),
                $"the unfloored overload took the other's floor under '{openKey}'; keys: {keys}");
            Assert.False(facts.AvailabilityAnnotations.ContainsKey("Host.init(rawValue:)"),
                $"an overloaded initializer's floor must not sit under its bare key; keys: {keys}");
        }
        finally { File.Delete(path); }
    }

    [SkippableTheory]
    [InlineData(false, "rawValue: Swift.String", "init(rawValue:)")]
    [InlineData(true, "rawValue: Swift.String", "init(rawValue:)")]
    [InlineData(false, "", "init()")]
    [InlineData(true, "", "init()")]
    public void OverloadsDifferingOnlyInAsync_KeepTheirOwnFloors(bool floorTheAsyncOverload, string parameters, string printedName)
    {
        var binaryPath = ResolveBinaryOrSkip(nameof(OverloadsDifferingOnlyInAsync_KeepTheirOwnFloors));
        // Swift overloads on `async`, and an async initializer and its sync sibling have the same
        // parameters. Unmarked, the two would share one key, and the walker would merge their
        // annotations under it: the sync initializer would take the async one's floor (or the
        // other way round). The async marker keeps them apart on the producer (the real walker)
        // and on both consumers (the ABI parser, from the method's declared async, and the
        // foreign-extension lookup, from the raw signature), with or without parameters.
        const string floor = "@available(iOS 99, macOS 99, tvOS 99, macCatalyst 99, *)";
        var source = $$"""
            // swift-module-flags: -module-name Kit
            public struct Host {
              {{(floorTheAsyncOverload ? floor : "")}}
              public init({{parameters}}) async
              {{(floorTheAsyncOverload ? "" : floor)}}
              public init({{parameters}})
            }
            """;
        var path = WriteTempFile(source);
        try
        {
            var facts = new SwiftSyntaxInterfaceFactsProducer(binaryPath).Produce(path, NullLogger.Instance).Facts;
            var keys = string.Join(", ", facts.AvailabilityAnnotations!.Keys.Where(k => k.StartsWith("Host.", StringComparison.Ordinal)));

            var abiParameters = parameters.Length == 0 ? Array.Empty<string>() : new[] { "Swift.String" };
            var node = SwiftABIParserRuntimeTests.MakeAbiFunctionNode("init", printedName, "Kit.Host", abiParameters);
            var asyncSig = SwiftABIParser.ComputeAbiParamSignature(node, markInOut: true, markAsync: true);
            var syncSig = SwiftABIParser.ComputeAbiParamSignature(node, markInOut: true);
            Assert.NotEqual(asyncSig, syncSig);
            var clauseTypes = parameters.Length == 0
                ? Array.Empty<string>()
                : MemberSignatureNormalizer.ExtractParamTypesFromSwiftClause(parameters).ToArray();
            Assert.Equal(asyncSig, MemberSignatureNormalizer.BuildAvailabilitySignature(clauseTypes, isAsync: true));
            Assert.Equal(syncSig, MemberSignatureNormalizer.BuildAvailabilitySignature(clauseTypes));

            // Read as the consumers read it, bare-key fallback included: the unfloored overload
            // finds no floor of the other's under its own key or under the bare one.
            var bareKey = $"Host.{printedName}";
            var (flooredSig, openSig) = floorTheAsyncOverload ? (asyncSig, syncSig) : (syncSig, asyncSig);
            Assert.True(MemberSignatureNormalizer.TryGetMemberAvailability(facts.AvailabilityAnnotations!, bareKey, flooredSig, out var floored),
                $"no availability for the floored overload ('{flooredSig}'); keys: {keys}");
            Assert.Contains(floored!, a => a.Platform == "iOS" && a.IntroducedVersion == "99");
            Assert.False(MemberSignatureNormalizer.TryGetMemberAvailability(facts.AvailabilityAnnotations!, bareKey, openSig, out var open)
                    && open.Any(a => a.IntroducedVersion == "99"),
                $"the unfloored overload ('{openSig}') took the other's floor; keys: {keys}");
        }
        finally { File.Delete(path); }
    }

    [SkippableFact]
    public void OptionalAndParenthesizedOpaqueOverloads_KeepTheirOwnFloors()
    {
        var binaryPath = ResolveBinaryOrSkip(nameof(OptionalAndParenthesizedOpaqueOverloads_KeepTheirOwnFloors));
        // `(some P)?` and `some (P)` are different parameter types; the floored `some (P)` overload
        // must reach its own ABI key, and must not reach the always-available optional one.
        var source = """
            // swift-module-flags: -module-name Kit
            public protocol FloorP { }
            public struct Host {
              public func take(_ p: (some FloorP)?)
            }
            @available(iOS 99, macOS 99, tvOS 99, macCatalyst 99, *)
            extension Host {
              public func take(_ p: some (FloorP))
            }
            """;
        var path = WriteTempFile(source);
        try
        {
            var facts = new SwiftSyntaxInterfaceFactsProducer(binaryPath).Produce(path, NullLogger.Instance).Facts;
            var keys = string.Join(", ", facts.AvailabilityAnnotations!.Keys.Where(k => k.StartsWith("Host.", StringComparison.Ordinal)));

            var floored = SwiftABIParserRuntimeTests.MakeAbiFunctionNode("take", "take(_:)", "Kit.Host", "τ_0_0");
            floored.GenericSig = "<τ_0_0 where τ_0_0 : Kit.FloorP>";
            var flooredKey = MemberSignatureNormalizer.ComposeKey("Host.take(_:)", SwiftABIParser.ComputeAbiParamSignature(floored));
            Assert.True(facts.AvailabilityAnnotations!.TryGetValue(flooredKey, out var flooredAnnotations), $"no availability under '{flooredKey}'; keys: {keys}");
            Assert.Contains(flooredAnnotations!, a => a.Platform == "iOS" && a.IntroducedVersion == "99");

            var optional = SwiftABIParserRuntimeTests.MakeAbiFunctionNode("take", "take(_:)", "Kit.Host", "τ_0_0?");
            optional.GenericSig = "<τ_0_0 where τ_0_0 : Kit.FloorP>";
            var optionalKey = MemberSignatureNormalizer.ComposeKey("Host.take(_:)", SwiftABIParser.ComputeAbiParamSignature(optional));
            Assert.NotEqual(flooredKey, optionalKey);
            Assert.False(facts.AvailabilityAnnotations.TryGetValue(optionalKey, out var optionalAnnotations)
                && optionalAnnotations.Any(a => a.IntroducedVersion == "99"),
                $"the optional overload took the floored overload's floor under '{optionalKey}'; keys: {keys}");
        }
        finally { File.Delete(path); }
    }

    [SkippableFact]
    public void OptionalCompositionAndNestedGroupOverloads_KeepTheirOwnFloors()
    {
        var binaryPath = ResolveBinaryOrSkip(nameof(OptionalCompositionAndNestedGroupOverloads_KeepTheirOwnFloors));
        // The floored `(any FloorR & FloorP)?` overload must not lend its floor to the required
        // `any FloorP & FloorR` one, and the floored `some (FloorR & (FloorQ & FloorP))` must reach
        // the ABI key of its flat requirement list.
        var source = """
            // swift-module-flags: -module-name Kit
            public protocol FloorP { }
            public protocol FloorQ { }
            public protocol FloorR { }
            public struct Host {
              public func take(_ p: any FloorP & FloorR)
              public func take(_ p: some FloorQ)
            }
            @available(iOS 99, macOS 99, tvOS 99, macCatalyst 99, *)
            extension Host {
              public func take(_ p: (any FloorR & FloorP)?)
              public func take(_ p: some (FloorR & (FloorQ & FloorP)))
            }
            """;
        var path = WriteTempFile(source);
        try
        {
            var facts = new SwiftSyntaxInterfaceFactsProducer(binaryPath).Produce(path, NullLogger.Instance).Facts;
            var keys = string.Join(", ", facts.AvailabilityAnnotations!.Keys.Where(k => k.StartsWith("Host.", StringComparison.Ordinal)));
            string KeyOf(string printedName, string? genericSig = null)
            {
                var node = SwiftABIParserRuntimeTests.MakeAbiFunctionNode("take", "take(_:)", "Kit.Host", printedName);
                if (genericSig != null) node.GenericSig = genericSig;
                return MemberSignatureNormalizer.ComposeKey("Host.take(_:)", SwiftABIParser.ComputeAbiParamSignature(node));
            }
            bool Floored(string key) => facts.AvailabilityAnnotations!.TryGetValue(key, out var a) && a.Any(x => x.IntroducedVersion == "99");

            Assert.True(Floored(KeyOf("(any Kit.FloorP & Kit.FloorR)?")), $"optional composition lost its floor; keys: {keys}");
            Assert.False(Floored(KeyOf("any Kit.FloorP & Kit.FloorR")), $"required composition took the optional overload's floor; keys: {keys}");
            Assert.True(Floored(KeyOf("τ_0_0", "<τ_0_0 where τ_0_0 : Kit.FloorP, τ_0_0 : Kit.FloorQ, τ_0_0 : Kit.FloorR>")),
                $"nested-group opaque overload lost its floor; keys: {keys}");
        }
        finally { File.Delete(path); }
    }

    // The interface and ABI spellings in the overload-key tests below are what Xcode 27.2's
    // swiftc writes for the same declarations (the `.swiftinterface` text and each parameter's
    // ABI-descriptor `printedName` and `genericSig`).

    [SkippableFact]
    public void CrossModuleSameNamedCompositions_NeverLendEachOtherAFloor()
    {
        var binaryPath = ResolveBinaryOrSkip(nameof(CrossModuleSameNamedCompositions_NeverLendEachOtherAFloor));
        // `P` and `Q` are declared in both `Aaa` and `Zzz`. The two compositions of each pair are
        // different types that normalize to one key, so the key must not carry either floor.
        var source = """
            // swift-module-flags: -module-name Host
            import Aaa
            import Zzz
            public struct Host {
              public func crossed(_ x: any Aaa::Q & Zzz::P)
              @available(iOS 99, macOS 99, tvOS 99, macCatalyst 99, *)
              public func crossed(_ x: any Aaa::P & Zzz::Q)
              public func opq(_ x: some Aaa.Q & Zzz.P)
              @available(iOS 99, macOS 99, tvOS 99, macCatalyst 99, *)
              public func opq(_ x: some Aaa.P & Zzz.Q)
            }
            """;
        using var facts = ProduceKeyedFacts(source, "Host");
        Assert.False(facts.Floored("crossed(_:)", "any Aaa.Q & Zzz.P"), $"the unfloored existential took its namesake's floor; keys: {facts.Keys}");
        Assert.False(facts.Floored("opq(_:)", "τ_0_0", "<τ_0_0 where τ_0_0 : Aaa.Q, τ_0_0 : Zzz.P>"),
            $"the unfloored opaque overload took its namesake's floor; keys: {facts.Keys}");
    }

    /// <summary>
    /// Two overloads whose parameter types differ only in their qualifier (<c>Outer.Kind</c> and
    /// <c>Other.Kind</c>) share a plain signature, so a floor on one cannot be stored under it; it is
    /// stored under the qualified signature instead, and only its own overload reads it. Before, the
    /// floored overload lost its floor and bound with none.
    /// </summary>
    [SkippableFact]
    public void OverloadsDifferingOnlyInTheirTypesQualifier_KeepTheirOwnFloor()
    {
        var source = """
            // swift-module-flags: -module-name Kit
            public struct Host {
              @available(iOS 99, macOS 99, tvOS 99, macCatalyst 99, *)
              public func pick(_ k: Kit.Outer.Kind)
              public func pick(_ k: Kit.Other.Kind)
              @available(iOS 99, macOS 99, tvOS 99, macCatalyst 99, *)
              public func maybe(_ v: Swift.Int32?)
              public func maybe(_ v: Swift.Int32)
            }
            """;
        using var facts = ProduceKeyedFacts(source, "Host");
        Assert.True(facts.Floored("pick(_:)", "Kit.Outer.Kind"), $"the floored overload lost its floor; keys: {facts.Keys}");
        Assert.False(facts.Floored("pick(_:)", "Kit.Other.Kind"), $"the unfloored overload took its namesake's floor; keys: {facts.Keys}");
        Assert.True(facts.Floored("maybe(_:)", "Swift.Int32?"), $"the floored optional overload lost its floor; keys: {facts.Keys}");
        Assert.False(facts.Floored("maybe(_:)", "Swift.Int32"), $"the unfloored overload took its namesake's floor; keys: {facts.Keys}");
    }

    [SkippableFact]
    public void CanonicallyEquivalentProtocolNames_StayDistinctInTheKey()
    {
        var binaryPath = ResolveBinaryOrSkip(nameof(CanonicallyEquivalentProtocolNames_StayDistinctInTheKey));
        // `Café` (precomposed é) and `Café` (e + combining acute) are two protocols to both
        // compilers. Swift's String equality treats them as one; the key must keep both.
        const string pre = "Café", dec = "Café";
        var source = $$"""
            // swift-module-flags: -module-name Uni
            public protocol {{pre}} {}
            public protocol {{dec}} {}
            public struct Host {
              @available(iOS 99, macOS 99, tvOS 99, macCatalyst 99, *)
              public func take(_ x: any Uni::{{dec}} & Uni::{{pre}})
              public func take(_ x: Swift::Int)
              public func one(_ x: any Uni::{{pre}})
              @available(iOS 99, macOS 99, tvOS 99, macCatalyst 99, *)
              public func one(_ x: any Uni::{{dec}})
              @available(iOS 99, macOS 99, tvOS 99, macCatalyst 99, *)
              public func two(_ x: any Uni::{{pre}})
              @available(iOS 98, macOS 98, tvOS 98, macCatalyst 98, *)
              public func two(_ x: any Uni::{{dec}})
            }
            """;
        using var facts = ProduceKeyedFacts(source, "Host");
        Assert.True(facts.Floored("take(_:)", $"any Uni.{dec} & Uni.{pre}"), $"the composition lost its floor; keys: {facts.Keys}");
        Assert.True(facts.Floored("one(_:)", $"any Uni.{dec}"), $"the decomposed spelling lost its floor; keys: {facts.Keys}");
        Assert.False(facts.Floored("one(_:)", $"any Uni.{pre}"), $"the precomposed spelling took the other's floor; keys: {facts.Keys}");
        // Both floored: the two keys cannot both be stored, so neither is, and neither overload
        // takes the other's floor.
        Assert.False(facts.Floored("two(_:)", $"any Uni.{dec}"), $"the decomposed spelling took the other's floor; keys: {facts.Keys}");
    }

    [SkippableFact]
    public void ConcreteTypeNamedLikeAGenericParameter_KeepsItsOwnKey()
    {
        var binaryPath = ResolveBinaryOrSkip(nameof(ConcreteTypeNamedLikeAGenericParameter_KeepsItsOwnKey));
        // `Probe.τ_0_0` is a struct, not the anonymous generic parameter the ABI prints as `τ_0_0`.
        var source = """
            // swift-module-flags: -module-name Probe
            public protocol P {}
            public struct τ_0_0 {}
            public struct Host {
              public func take(_ x: some P, _ y: Probe::τ_0_0)
              public func take(_ x: (any Probe::P)?, _ y: (any Probe::P)?)
            }
            extension Host {
              @available(iOS 99, macOS 99, tvOS 99, macCatalyst 99, *)
              public func take(_ x: some P, _ y: (any Probe::P)?)
            }
            """;
        using var facts = ProduceKeyedFacts(source, "Host");
        const string sig = "<τ_0_0 where τ_0_0 : Probe.P>";
        Assert.True(facts.Floored("take(_:_:)", new[] { "τ_0_0", "(any Probe.P)?" }, sig), $"the floored overload lost its floor; keys: {facts.Keys}");
        Assert.False(facts.Floored("take(_:_:)", new[] { "τ_0_0", "Probe.τ_0_0" }, sig), $"the concrete-τ overload took the floor; keys: {facts.Keys}");
    }

    [SkippableFact]
    public void ExplicitOptionalSpellings_MatchTheirPostfixAbiSpelling()
    {
        var binaryPath = ResolveBinaryOrSkip(nameof(ExplicitOptionalSpellings_MatchTheirPostfixAbiSpelling));
        // The interface keeps `Optional<…>` as written; the ABI prints the postfix `?` form.
        var source = """
            // swift-module-flags: -module-name Opt
            public protocol P {}
            public protocol Q {}
            public struct Host {
              public func take(_ x: any Opt::P & Opt::Q)
              public func opq(_ x: (some P)?)
              public func opq(_ x: some P)
            }
            @available(iOS 99, macOS 99, tvOS 99, macCatalyst 99, *)
            extension Host {
              public func take(_ x: Swift::Optional<any Opt::P & Opt::Q>)
              public func opq(_ x: Swift::Optional<Swift::Optional<some P>>)
            }
            """;
        using var facts = ProduceKeyedFacts(source, "Host");
        const string sig = "<τ_0_0 where τ_0_0 : Opt.P>";
        Assert.True(facts.Floored("take(_:)", "(any Opt.P & Opt.Q)?"), $"Optional<any P & Q> lost its floor; keys: {facts.Keys}");
        Assert.False(facts.Floored("take(_:)", "any Opt.P & Opt.Q"), $"the required composition took the floor; keys: {facts.Keys}");
        Assert.True(facts.Floored("opq(_:)", "τ_0_0??", sig), $"Optional<Optional<some P>> lost its floor; keys: {facts.Keys}");
        Assert.False(facts.Floored("opq(_:)", "τ_0_0?", sig), $"(some P)? took the floor; keys: {facts.Keys}");
        Assert.False(facts.Floored("opq(_:)", "τ_0_0", sig), $"some P took the floor; keys: {facts.Keys}");
    }

    [SkippableFact]
    public void GroupedOpaqueConstraints_ReachTheirAbiKey()
    {
        var binaryPath = ResolveBinaryOrSkip(nameof(GroupedOpaqueConstraints_ReachTheirAbiKey));
        // `some (Q & (P))` groups a single member. A redundant member (`Child: P`, so the compiler
        // drops `P` from `some (Q & (P & Child))`) cannot be recovered from the interface; that
        // overload's key misses, and its floor must not reach any sibling.
        var source = """
            // swift-module-flags: -module-name Grp
            public protocol P {}
            public protocol Q {}
            public protocol Child : Grp::P {}
            public struct Host {
              public func take(_ x: Swift::Int)
              public func take(_ x: some Q)
            }
            @available(iOS 99, macOS 99, tvOS 99, macCatalyst 99, *)
            extension Host {
              public func take(_ x: some (Q & (P)))
              public func take(_ x: some (Q & (P & Child)))
            }
            """;
        using var facts = ProduceKeyedFacts(source, "Host");
        Assert.True(facts.Floored("take(_:)", "τ_0_0", "<τ_0_0 where τ_0_0 : Grp.P, τ_0_0 : Grp.Q>"),
            $"some (Q & (P)) lost its floor; keys: {facts.Keys}");
        Assert.False(facts.Floored("take(_:)", "Swift.Int"), $"the Int overload took a floor; keys: {facts.Keys}");
        Assert.False(facts.Floored("take(_:)", "τ_0_0", "<τ_0_0 where τ_0_0 : Grp.Q>"), $"some Q took a floor; keys: {facts.Keys}");
    }

    [SkippableFact]
    public void OpaqueConstraintsOverGenericArguments_ReachTheirAbiKey()
    {
        var binaryPath = ResolveBinaryOrSkip(nameof(OpaqueConstraintsOverGenericArguments_ReachTheirAbiKey));
        // A constraint that names a generic parameter, and a primary associated type, are rebuilt
        // from the ABI's requirements. Two primary arguments cannot be ordered from the
        // requirements, so those overloads get no key of their own and lend no floor.
        var source = """
            // swift-module-flags: -module-name Dep
            open class Base<T> {}
            public protocol Primary<Element> { associatedtype Element }
            public protocol Two<A, B> { associatedtype A; associatedtype B }
            public struct Host {
              public func take(_ x: Swift::Int, _ y: Swift::Int)
              public func prim(_ x: some Primary<String>)
              public func two(_ x: some Two<String, Int>)
              public func coll(_ x: Swift::Int, _ y: Swift::Int)
            }
            @available(iOS 99, macOS 99, tvOS 99, macCatalyst 99, *)
            extension Host {
              public func take<T>(_ x: T, _ y: some Base<T>)
              public func prim(_ x: some Primary<Int>)
              public func two(_ x: some Two<Int, String>)
              public func coll<T>(_ x: some Collection<T>, _ y: T)
            }
            """;
        using var facts = ProduceKeyedFacts(source, "Host");
        Assert.True(facts.FlooredSugared("take(_:_:)", new[] { "τ_0_0", "τ_0_1" }, "<τ_0_0, τ_0_1 where τ_0_1 : Dep.Base<τ_0_0>>", "<T>"),
            $"some Base<T> lost its floor; keys: {facts.Keys}");
        Assert.True(facts.Floored("prim(_:)", "τ_0_0", "<τ_0_0 where τ_0_0 : Dep.Primary, τ_0_0.Element == Swift.Int>"),
            $"some Primary<Int> lost its floor; keys: {facts.Keys}");
        Assert.False(facts.Floored("prim(_:)", "τ_0_0", "<τ_0_0 where τ_0_0 : Dep.Primary, τ_0_0.Element == Swift.String>"),
            $"some Primary<String> took the floor; keys: {facts.Keys}");
        Assert.True(facts.FlooredSugared("coll(_:_:)", new[] { "τ_0_1", "τ_0_0" }, "<τ_0_0, τ_0_1 where τ_0_0 == τ_0_1.Element, τ_0_1 : Swift.Collection>", "<T>"),
            $"some Collection<T> lost its floor; keys: {facts.Keys}");
        Assert.False(facts.Floored("two(_:)", "τ_0_0", "<τ_0_0 where τ_0_0 : Dep.Two, τ_0_0.A == Swift.String, τ_0_0.B == Swift.Int>"),
            $"some Two<String, Int> took the floor; keys: {facts.Keys}");
    }

    /// <summary>
    /// The walker's availability facts for one interface, looked up the way
    /// <see cref="SwiftABIParser"/> looks a member up: its disambiguated key first, then the bare key.
    /// </summary>
    private sealed class KeyedFacts : IDisposable
    {
        private readonly string _path;
        private readonly string _type;
        private readonly IReadOnlyDictionary<string, List<AvailabilityAnnotation>> _annotations;

        public KeyedFacts(string path, string type, IReadOnlyDictionary<string, List<AvailabilityAnnotation>> annotations)
        {
            _path = path;
            _type = type;
            _annotations = annotations;
        }

        public string Keys => string.Join(", ", _annotations.Keys.Where(k => k.StartsWith(_type + ".", StringComparison.Ordinal)));

        public bool Floored(string printedName, string parameter, string? genericSig = null) =>
            FlooredSugared(printedName, new[] { parameter }, genericSig, null);

        public bool Floored(string printedName, string[] parameters, string? genericSig = null) =>
            FlooredSugared(printedName, parameters, genericSig, null);

        public bool FlooredSugared(string printedName, string[] parameters, string? genericSig, string? sugaredSig)
        {
            var node = SwiftABIParserRuntimeTests.MakeAbiFunctionNode(printedName.Split('(')[0], printedName, "()", parameters);
            node.GenericSig = genericSig;
            node.sugared_genericSig = sugaredSig;
            var bareKey = $"{_type}.{printedName}";
            // The parser's own lookup: the plain signature, then the qualified one, then the bare key.
            var signature = SwiftABIParser.ComputeAbiParamSignature(node);
            var found = MemberSignatureNormalizer.TryGetMemberAvailability(_annotations, bareKey,
                string.IsNullOrEmpty(signature) ? null : signature, out var annotations, SwiftABIParser.ComputeAbiQualifiedSignature(node));
            return found && annotations!.Any(a => a.IntroducedVersion == "99");
        }

        public void Dispose() => File.Delete(_path);
    }

    private static KeyedFacts ProduceKeyedFacts(string source, string type)
    {
        var binaryPath = ResolveBinaryOrSkip(type);
        var path = WriteTempFile(source);
        var facts = new SwiftSyntaxInterfaceFactsProducer(binaryPath).Produce(path, NullLogger.Instance).Facts;
        return new KeyedFacts(path, type, facts.AvailabilityAnnotations!);
    }

    [SkippableFact]
    public void AnyAppleOSAvailability_ExpandsToEachAppleOSTheDeclarationDoesNotName()
    {
        var annotations = ProduceAvailability("""
            // swift-module-flags: -module-name Kit
            @available(anyAppleOS 27.0, *)
            @available(watchOS, unavailable)
            @available(tvOS, unavailable)
            public struct Redeem { }
            public struct Host {
              @available(anyAppleOS 27.2, *)
              public func token() -> Swift::Int
              @available(anyAppleOS, deprecated: 27.2, message: "use token()")
              public func legacy() -> Swift::Int
              @available(anyAppleOS 27.0, *)
              @available(macOS 26.0, iOS 26.4, *)
              public func early() -> Swift::Int
              @available(anyAppleOS 27.0, *)
              @available(macOSApplicationExtension 26.0, *)
              public func extensionEarly() -> Swift::Int
            }
            @available(macOS 26.0, *)
            extension Host {
              @available(anyAppleOS 27.0, *)
              public func scoped() -> Swift::Int
            }
            """, out var path);
        try
        {
            static string[] Introduced(List<AvailabilityAnnotation> list) => list
                .Where(a => a.IntroducedVersion != null)
                .Select(a => $"{a.Platform} {a.IntroducedVersion}").OrderBy(s => s, StringComparer.Ordinal).ToArray();

            var redeem = annotations["Redeem"];
            Assert.Equal(new[] { "iOS 27.0", "macOS 27.0", "visionOS 27.0" }, Introduced(redeem));
            Assert.Contains(redeem, a => a.Platform == "tvOS" && a.IsUnconditionallyUnavailable);
            Assert.Contains(redeem, a => a.Platform == "watchOS" && a.IsUnconditionallyUnavailable);
            Assert.DoesNotContain(redeem, a => a.Platform == "anyAppleOS");

            Assert.Equal(new[] { "iOS 27.2", "macOS 27.2", "tvOS 27.2", "visionOS 27.2", "watchOS 27.2" },
                Introduced(annotations["Host.token()"]));
            var legacy = annotations["Host.legacy()"];
            Assert.Equal(5, legacy.Count);
            Assert.All(legacy, a =>
            {
                Assert.Equal("27.2", a.DeprecatedVersion);
                Assert.Equal("use token()", a.Message);
            });

            // Swift lets a platform record on the same declaration replace the umbrella, even
            // with an earlier version; visionOS follows the named iOS record.
            Assert.Equal(new[] { "iOS 26.4", "macOS 26.0", "tvOS 27.0", "watchOS 27.0" },
                Introduced(annotations["Host.early()"]));
            // An application-extension record governs only extension code, so the umbrella
            // still floors the app's macOS.
            Assert.Contains(annotations["Host.extensionEarly()"], a => a.Platform == "macOS" && a.IntroducedVersion == "27.0");
            // An enclosing extension's record is a separate level: the inner umbrella still
            // raises macOS to 27.0.
            Assert.Contains(annotations["Host.scoped()"], a => a.Platform == "macOS" && a.IntroducedVersion == "27.0");
        }
        finally { File.Delete(path); }
    }

    [SkippableTheory]
    [InlineData(".")]
    [InlineData("::")]
    public void ModuleQualifications_KeepOriginalUtf8SourcePositionsAndLiteralMessages(string separator)
    {
        var binaryPath = ResolveBinaryOrSkip(nameof(ModuleQualifications_KeepOriginalUtf8SourcePositionsAndLiteralMessages));
        var prefix = $"@available(*, deprecated, message: \"é::🧬\") @_Concurrency{separator}MainActor ";
        var path = WriteTempFile(prefix + "public struct Marked { }\n");
        try
        {
            var facts = new SwiftSyntaxInterfaceFactsProducer(binaryPath).Produce(path, NullLogger.Instance).Facts;
            var expectedColumn = System.Text.Encoding.UTF8.GetByteCount(prefix) + 1;
            foreach (var position in new[] { facts.MainActorTypePositions!["Marked"], facts.AvailabilityAnnotationPositions!["Marked"] })
            {
                Assert.Equal(path, position.FilePath);
                Assert.Equal(1, position.Line);
                Assert.Equal(expectedColumn, position.Column);
            }
            Assert.Equal("é::🧬", Assert.Single(facts.AvailabilityAnnotations!["Marked"]).Message);
        }
        finally { File.Delete(path); }
    }

    #region Actor isolation — imported custom global actor at member level

    /// <summary>
    /// Member-level isolation to an imported custom global actor. A member annotated with
    /// a global actor imported from ANOTHER module (<c>@SomeMod.RemoteActor func work()</c>,
    /// with no <c>actor RemoteActor</c> declared in this file) must be recognized as
    /// actor-isolated so the generator surfaces it as a <c>Task&lt;T&gt;</c> API — calling
    /// it from outside that actor's domain requires <c>await</c> exactly like a same-file
    /// custom actor. SwiftSyntax closes the gap by enabling the imported
    /// <c>@(?:\w+\.)+(?!MainActor\b)(\w*Actor)\b</c> heuristic at the member level, the same
    /// fallback it already used for type-level <c>customActorIsolatorMap</c>. There is no
    /// corpus library that exercises this (the one imported actor in the corpus, a
    /// document-scanning SDK's <c>ProcessingActor</c>, is declared same-file and caught by the local
    /// short-name set), so this test is the durable guard for the divergence.
    /// </summary>
    [SkippableFact]
    public void MemberIsolatedToImportedCustomActor_IsActorIsolated()
    {
        var binaryPath = ResolveBinaryOrSkip(nameof(MemberIsolatedToImportedCustomActor_IsActorIsolated));
        // `RemoteActor` is NOT declared in this file — it is imported from `SomeMod`, so the
        // local short-name set is empty and only the imported heuristic can match it.
        var path = WriteTempFile(
            "public class RemoteThing {\n" +
            "  @SomeMod.RemoteActor public func remoteWork()\n" +
            "  public func localWork()\n" +
            "}\n");
        try
        {
            var swiftSyntax = new SwiftSyntaxInterfaceFactsProducer(binaryPath).Produce(path, NullLogger.Instance);

            Assert.Contains(InterfaceFactKind.ActorIsolatedMembers, swiftSyntax.CoveredFacts);
            var isolated = swiftSyntax.Facts.ActorIsolatedMembers;
            Assert.NotNull(isolated);

            // The imported-actor-isolated member is detected...
            Assert.Contains("RemoteThing.remoteWork()", isolated!);
            // ...its un-isolated sibling is not...
            Assert.DoesNotContain("RemoteThing.localWork()", isolated!);

            // ...and a custom (non-Main) actor never lands in the MainActor subset, which
            // controls whether the API is exposed as sync (@MainActor) vs Task<T> (custom).
            var mainIsolated = swiftSyntax.Facts.MainActorIsolatedMembers;
            Assert.NotNull(mainIsolated);
            Assert.DoesNotContain("RemoteThing.remoteWork()", mainIsolated!);
        }
        finally
        {
            File.Delete(path);
        }
    }

    #endregion

    #region Source provenance — positions for MainActor / availability / convention(c)

    [SkippableFact]
    public void MainActorType_EmitsLineAndColumnFromTypeDeclaration()
    {
        // Line 1: header import
        // Line 2: blank
        // Line 3: @MainActor pending annotation
        // Line 4: type declaration — position should point here
        var positions = ProducePositions(
            "import Swift\n" +
            "\n" +
            "@MainActor\n" +
            "public struct Widget {\n" +
            "}\n",
            f => f.MainActorTypePositions,
            out var path);
        try
        {
            Assert.True(positions.TryGetValue("Widget", out var pos), "Widget should have a recorded position.");
            Assert.Equal(path, pos.FilePath);
            Assert.Equal(4, pos.Line);
            // "public struct Widget" begins at column 1 (no leading whitespace).
            Assert.Equal(1, pos.Column);
        }
        finally { File.Delete(path); }
    }

    [SkippableFact]
    public void MainActorType_RecordsLeadingWhitespaceColumn()
    {
        // Indented type — column must reflect the leading whitespace, not start at 1.
        // "  public struct Inner" — "public" begins at column 3.
        var positions = ProducePositions(
            "public struct Outer {\n" +
            "  @MainActor\n" +
            "  public struct Inner {\n" +
            "  }\n" +
            "}\n",
            f => f.MainActorTypePositions,
            out var path);
        try
        {
            // Outer.Inner is the qualified path for the nested @MainActor type.
            Assert.True(positions.TryGetValue("Outer.Inner", out var pos), "Outer.Inner should have a recorded position.");
            Assert.Equal(3, pos.Line);
            Assert.Equal(3, pos.Column);
        }
        finally { File.Delete(path); }
    }

    [SkippableFact]
    public void Availability_EmitsLineAndColumnAtDeclaration()
    {
        // Line 1: header
        // Line 2: pending @available
        // Line 3: type — position should point here, NOT at the annotation line
        var positions = ProducePositions(
            "import Foundation\n" +
            "@available(iOS 16.0, *)\n" +
            "public struct Gadget {\n" +
            "}\n",
            f => f.AvailabilityAnnotationPositions,
            out var path);
        try
        {
            Assert.True(positions.TryGetValue("Gadget", out var pos), "Gadget should have a recorded position.");
            Assert.Equal(path, pos.FilePath);
            Assert.Equal(3, pos.Line);
            Assert.Equal(1, pos.Column);
        }
        finally { File.Delete(path); }
    }

    [SkippableFact]
    public void Availability_InlineAnnotation_ColumnSkipsPastAtToken()
    {
        // `@available(iOS 16, *) public struct Inline {` — the column should point at
        // `public` (after the inline @available), not at `@`.
        var positions = ProducePositions(
            "import Foundation\n" +
            "@available(iOS 16.0, *) public struct Inline {\n" +
            "}\n",
            f => f.AvailabilityAnnotationPositions,
            out var path);
        try
        {
            Assert.True(positions.TryGetValue("Inline", out var pos), "Inline should have a recorded position.");
            Assert.Equal(2, pos.Line);
            // "@available(iOS 16.0, *) " is 24 chars; "public" starts at column 25.
            Assert.Equal(25, pos.Column);
        }
        finally { File.Delete(path); }
    }

    [SkippableFact]
    public void Availability_QualifiedInlineAttribute_ColumnSkipsPastDottedAt()
    {
        // Swiftinterface attributes can be dotted (`@_Concurrency.MainActor`,
        // `@Module.Actor`). The annotation skipper must walk through the dot-separated
        // identifier components, not stop at the first `.`.
        var positions = ProducePositions(
            "import Foundation\n" +
            "@available(iOS 16.0, *) @_Concurrency.MainActor public struct Stacked {\n" +
            "}\n",
            f => f.AvailabilityAnnotationPositions,
            out var path);
        try
        {
            Assert.True(positions.TryGetValue("Stacked", out var pos), "Stacked should have a recorded position.");
            Assert.Equal(2, pos.Line);
            // "@available(iOS 16.0, *) @_Concurrency.MainActor " is 48 chars; "public" at column 49.
            Assert.Equal(49, pos.Column);
        }
        finally { File.Delete(path); }
    }

    [SkippableFact]
    public void ConventionCProtocol_EmitsPositionAtProtocolHeader()
    {
        // Line 1: header
        // Line 2: blank
        // Line 3: protocol declaration — position target
        // Line 4: convention(c) param triggers detection
        var positions = ProducePositions(
            "import Swift\n" +
            "\n" +
            "public protocol Callback {\n" +
            "  func register(_ cb: @convention(c) (Swift.Int) -> Swift.Void)\n" +
            "}\n",
            f => f.ConventionCProtocolPositions,
            out var path);
        try
        {
            Assert.True(positions.TryGetValue("Callback", out var pos), "Callback should have a recorded position.");
            Assert.Equal(path, pos.FilePath);
            Assert.Equal(3, pos.Line);
            Assert.Equal(1, pos.Column);
        }
        finally { File.Delete(path); }
    }

    [SkippableFact]
    public void NonexistentInputFile_ReturnsEmptyAndZeroCoverage()
    {
        var binaryPath = ResolveBinaryOrSkip(nameof(NonexistentInputFile_ReturnsEmptyAndZeroCoverage));
        var bogus = "/tmp/nonexistent-" + Guid.NewGuid() + ".swiftinterface";
        var result = new SwiftSyntaxInterfaceFactsProducer(binaryPath).Produce(bogus, NullLogger.Instance);
        // A missing swiftinterface yields zero coverage and null fact payloads (NOT fabricated
        // empties) — callers treat "no file" as "facts unknown", not "facts empty".
        Assert.Empty(result.CoveredFacts);
        Assert.Null(result.Facts.MainActorTypes);
        Assert.Null(result.Facts.MainActorTypePositions);
        Assert.Null(result.Facts.AvailabilityAnnotationPositions);
        Assert.Null(result.Facts.ConventionCProtocolPositions);
        Assert.Null(result.Facts.TypedThrowsErrors);
    }

    #endregion

    #region Closure parameter attributes — typealiased closure types

    /// <summary>
    /// A closure parameter spelled through a typealias carries the alias's <c>@MainActor</c> /
    /// <c>@Sendable</c> attributes, which the ABI descriptor desugars away. The fact must follow
    /// the alias — module-qualified, scope-qualified, optional, or relative — or a synthesized
    /// witness declares a plain closure and fails its conformance. A name that matches aliases
    /// with different attributes must resolve to nothing rather than a guess.
    /// </summary>
    [SkippableTheory]
    [InlineData(".")]
    [InlineData("::")]
    public void ClosureParameterAttributes_FollowTypealiases(string separator)
    {
        var binaryPath = ResolveBinaryOrSkip(nameof(ClosureParameterAttributes_FollowTypealiases));
        var path = WriteTempFile((
            "import Swift\n" +
            "public typealias CompletionBlock = @MainActor @Sendable (Swift.String?) -> Swift.Void\n" +
            "public typealias PlainBlock = (Swift.Int) -> Swift.Void\n" +
            "public class Outer {\n" +
            "  public typealias Handler = @Sendable (Swift.Int) -> Swift.Void\n" +
            "}\n" +
            "public enum First { public typealias Callback = @MainActor () -> Swift.Void }\n" +
            "public enum Second { public typealias Callback = @Sendable () -> Swift.Void }\n" +
            "public protocol Service {\n" +
            "  func qualified(completion: @escaping Kit.CompletionBlock)\n" +
            "  func optional(completion: Kit.CompletionBlock?)\n" +
            "  func scoped(handler: @escaping Outer.Handler)\n" +
            "  func plain(block: @escaping PlainBlock)\n" +
            "  func ambiguous(callback: @escaping Callback)\n" +
            "  func spelled(block: @escaping @Sendable () -> Swift.Void)\n" +
            "}\n").Replace("Swift.", "Swift" + separator).Replace("Kit.", "Kit" + separator));
        try
        {
            var result = new SwiftSyntaxInterfaceFactsProducer(binaryPath).Produce(path, NullLogger.Instance);
            var attrs = result.Facts.ClosureParameterAttributes;
            Assert.NotNull(attrs);

            List<string> Only(string key)
            {
                Assert.True(attrs!.TryGetValue(key, out var perParam), $"missing closure attribute fact for {key}");
                return Assert.Single(perParam!);
            }

            Assert.Equal(new[] { "MainActor", "Sendable" }, Only("Service.qualified(completion:)"));
            Assert.Equal(new[] { "MainActor", "Sendable" }, Only("Service.optional(completion:)"));
            Assert.Equal(new[] { "Sendable" }, Only("Service.scoped(handler:)"));
            Assert.Equal(new[] { "Sendable" }, Only("Service.spelled(block:)"));
            foreach (var key in new[] { "Service.plain(block:)", "Service.ambiguous(callback:)" })
            {
                if (attrs!.TryGetValue(key, out var perParam))
                    Assert.All(perParam, param => Assert.Empty(param));
            }
        }
        finally { File.Delete(path); }
    }

    #endregion

    #region Protocol-extension members — mutating detection

    [SkippableFact]
    public void ProtocolExtensionMember_MutatingDetectionDiscriminatesPerMethod()
    {
        var binaryPath = ResolveBinaryOrSkip(nameof(ProtocolExtensionMember_MutatingDetectionDiscriminatesPerMethod));
        var path = WriteTempFile(
            "import Swift\n" +
            "public protocol MutablePersistableRecord {\n" +
            "}\n" +
            "extension RecordStore.MutablePersistableRecord {\n" +
            "  public mutating func upsert(_ db: Swift.Int) throws\n" +
            "  public func doWork()\n" +
            "}\n");
        try
        {
            var result = new SwiftSyntaxInterfaceFactsProducer(binaryPath).Produce(path, NullLogger.Instance);
            var methods = result.Facts.ProtocolExtensionMethods;
            Assert.NotNull(methods);
            Assert.True(methods!.TryGetValue("RecordStore.MutablePersistableRecord", out var decls),
                "Protocol-extension methods should be keyed by the protocol's qualified name.");

            var upsert = Assert.Single(decls!, d => d.MethodName == "upsert");
            Assert.True(upsert.IsMutating, "`mutating func upsert` should set IsMutating.");

            var doWork = Assert.Single(decls!, d => d.MethodName == "doWork");
            Assert.False(doWork.IsMutating, "Non-mutating `func doWork` should leave IsMutating false.");
        }
        finally { File.Delete(path); }
    }

    [SkippableFact]
    public void ProtocolExtensionProperty_MutatingGetterIsRecordedAsMutating()
    {
        var binaryPath = ResolveBinaryOrSkip(nameof(ProtocolExtensionProperty_MutatingGetterIsRecordedAsMutating));
        var path = WriteTempFile(
            "import Swift\n" +
            "public protocol Ticker {\n" +
            "}\n" +
            "extension TickModule.Ticker {\n" +
            "  public var tick: Swift.Int32 {\n" +
            "    mutating get\n" +
            "    set\n" +
            "  }\n" +
            "  public var level: Swift.Int32 {\n" +
            "    get\n" +
            "    set\n" +
            "  }\n" +
            "  public var peek: Swift.Int32 {\n" +
            "    get\n" +
            "  }\n" +
            "}\n");
        try
        {
            var result = new SwiftSyntaxInterfaceFactsProducer(binaryPath).Produce(path, NullLogger.Instance);
            Assert.True(result.Facts.ProtocolExtensionMethods!.TryGetValue("TickModule.Ticker", out var decls));

            // A `mutating get` takes the receiver inout, so a read writes it back.
            Assert.True(Assert.Single(decls!, d => d.MethodName == "tick").IsMutating);
            // A plain getter does not, settable or not; the setter's own mutation is the setter's.
            Assert.False(Assert.Single(decls!, d => d.MethodName == "level").IsMutating);
            Assert.False(Assert.Single(decls!, d => d.MethodName == "peek").IsMutating);
        }
        finally { File.Delete(path); }
    }

    #endregion

    #region Extension declarations the reader does not take

    [SkippableFact]
    public void ExtensionDeclarationsOutsideTheCandidateShapes_AreRecordedAsDropped()
    {
        var binaryPath = ResolveBinaryOrSkip(nameof(ExtensionDeclarationsOutsideTheCandidateShapes_AreRecordedAsDropped));
        var path = WriteTempFile(
            "import Foundation\n" +
            "extension Foundation.Date {\n" +
            "  public static func + (lhs: Foundation.Date, rhs: Swift.Int) -> Foundation.Date\n" +
            "  public var `default`: Swift.Int { get }\n" +
            "  public var effectful: Swift.Int { get throws }\n" +
            "  public init(seed: Swift.Int)\n" +
            "  public subscript(index: Swift.Int) -> Swift.Int { get }\n" +
            "  public typealias Alias = Swift.Int\n" +
            "  public struct Nested {}\n" +
            "  public final func sealed()\n" +
            "  public struct `repeat` {}\n" +
            "  internal func hidden()\n" +
            "}\n" +
            "extension ObjectiveC.NSObject {\n" +
            "  public class func make(x: Swift.Int32) -> Swift.Int32\n" +
            "}\n" +
            "extension Swift.Array<Swift.Int> {\n" +
            "  public func total() -> Swift.Int\n" +
            "}\n" +
            "extension Foundation.Date\n" +
            "{\n" +
            "  public func later()\n" +
            "  public func `repeat`(count: Swift.Int)\n" +
            "}\n" +
            "extension Swift.Dictionary where Key == Swift.Int {\n" +
            "  public subscript(k: Swift.Int) -> Swift.Int { get }\n" +
            "}\n" +
            "extension Swift.Dictionary where Key == Swift.String {\n" +
            "  public subscript(k: Swift.Int) -> Swift.Int { get }\n" +
            "}\n");
        try
        {
            var facts = new SwiftSyntaxInterfaceFactsProducer(binaryPath).Produce(path, NullLogger.Instance).Facts;

            // A `class func` is a type member like a `static func`: taken, as static.
            var make = Assert.Single(facts.ExtensionMemberCandidates!, c => c.MethodName == "make");
            Assert.True(make.IsStatic);
            Assert.Equal("ObjectiveC.NSObject", make.ExtendedTypeName);
            // A keyword name escaped with backticks is the identifier inside them: taken, unescaped.
            Assert.Equal("public var default: Swift.Int { get }",
                Assert.Single(facts.ExtensionMemberCandidates!, c => c.MethodName == "default").RawSignature);

            var dropped = facts.DroppedExtensionCandidates!;
            Assert.Equal(
                new[]
                {
                    "Foundation.Date|operator|+|+(_:_:)|True",
                    "Foundation.Date|property|effectful|effectful|False",
                    "Foundation.Date|initializer|init|init(seed:)|False",
                    "Foundation.Date|subscript|subscript|subscript(_:)|False",
                    "Foundation.Date|typealias|Alias|Alias|False",
                    "Foundation.Date|type|Nested|Nested|False",
                    "Foundation.Date|method|sealed|sealed()|False",
                    "Foundation.Date|type|repeat|repeat|False",
                    "Swift.Array|method|total|total()|False",
                    "Foundation.Date|method|later|later()|False",
                    "Foundation.Date|method|repeat|repeat(count:)|False",
                    "Swift.Dictionary|subscript|subscript|subscript(_:)|False",
                    "Swift.Dictionary|subscript|subscript|subscript(_:)|False",
                },
                dropped.Select(d => $"{d.ExtendedTypeName}|{d.Kind}|{d.Name}|{d.PrintedName}|{d.IsStatic}"));
            Assert.All(dropped, d => Assert.False(string.IsNullOrWhiteSpace(d.Reason)));
            // Two declarations of one shape in differently constrained extensions stay apart.
            Assert.Equal(
                new[] { "where Key == Swift.Int", "where Key == Swift.String" },
                dropped.Where(d => d.ExtendedTypeName == "Swift.Dictionary").Select(d => d.WhereClause));
            // The header's generic arguments constrain the extension like a `where` clause.
            Assert.Equal("<Swift.Int>", Assert.Single(dropped, d => d.Name == "total").WhereClause);
            Assert.DoesNotContain(dropped, d => d.Name == "hidden");
            Assert.DoesNotContain(facts.ExtensionMemberCandidates!, c => c.MethodName is "total" or "later" or "sealed");
        }
        finally { File.Delete(path); }
    }

    /// <summary>
    /// An extension of another module's type is not an extension of this module's protocol of the
    /// same name: only an extension of the interface's own protocol is a protocol extension.
    /// </summary>
    [SkippableFact]
    public void ExtensionOfAnotherModulesTypeNamedLikeALocalProtocol_IsNotAProtocolExtension()
    {
        var binaryPath = ResolveBinaryOrSkip(nameof(ExtensionOfAnotherModulesTypeNamedLikeALocalProtocol_IsNotAProtocolExtension));
        var path = WriteTempFile(
            "// swift-module-flags: -module-name Kit\n" +
            "public protocol Array {}\n" +
            "extension Kit.Array {\n" +
            "  public func own() -> Swift.Int\n" +
            "}\n" +
            "extension Swift.Array where Element == Swift.Int32 {\n" +
            "  public static func foreign() -> Swift.Int\n" +
            "}\n");
        try
        {
            var facts = new SwiftSyntaxInterfaceFactsProducer(binaryPath).Produce(path, NullLogger.Instance).Facts;

            var members = facts.ProtocolExtensionMethods!.SelectMany(p => p.Value).Select(m => m.MethodName).ToList();
            Assert.Contains("own", members);
            Assert.DoesNotContain("foreign", members);
        }
        finally { File.Delete(path); }
    }

    /// <summary>
    /// A keyword member name is escaped in the interface (<c>func `case`()</c>); the extension member is
    /// the identifier inside the backticks, as every other walker reads it. It is taken as a member
    /// (of a protocol extension and of another module's type alike) with its name and raw signature
    /// spelled unescaped, since the signature's readers anchor on <c>func &lt;name&gt;</c>.
    /// </summary>
    [SkippableFact]
    public void ExtensionMemberWithAKeywordName_IsTakenUnescaped()
    {
        var binaryPath = ResolveBinaryOrSkip(nameof(ExtensionMemberWithAKeywordName_IsTakenUnescaped));
        var path = WriteTempFile(
            "// swift-module-flags: -module-name Kit\n" +
            "public protocol Shape {}\n" +
            "extension Kit.Shape {\n" +
            "  public func `case`() -> Swift.Int32\n" +
            "  public func `default`(for value: Swift.Int32) -> Swift.Int32\n" +
            "  public var `repeat`: Swift.Int32 {\n" +
            "    get\n" +
            "  }\n" +
            "}\n" +
            "extension Foundation.Date {\n" +
            "  public func `switch`(_ value: Swift.Int32) -> Swift.Int32\n" +
            "}\n");
        try
        {
            var facts = new SwiftSyntaxInterfaceFactsProducer(binaryPath).Produce(path, NullLogger.Instance).Facts;

            var protocolMembers = facts.ProtocolExtensionMethods!["Kit.Shape"];
            var caseMember = Assert.Single(protocolMembers, m => m.MethodName == "case");
            Assert.Equal("case()", caseMember.PrintedName);
            Assert.Equal("public func case() -> Swift.Int32", caseMember.RawSignature);
            var defaultMember = Assert.Single(protocolMembers, m => m.MethodName == "default");
            Assert.Equal("default(for:)", defaultMember.PrintedName);
            Assert.Contains("func default(for value: Swift.Int32)", defaultMember.RawSignature);
            var repeatMember = Assert.Single(protocolMembers, m => m.MethodName == "repeat");
            Assert.True(repeatMember.IsProperty);
            Assert.StartsWith("public var repeat: Swift.Int32", repeatMember.RawSignature);

            var foreign = Assert.Single(facts.ExtensionMemberCandidates!, c => c.MethodName == "switch");
            Assert.Equal("Foundation.Date", foreign.ExtendedTypeName);
            Assert.Equal("public func switch(_ value: Swift.Int32) -> Swift.Int32", foreign.RawSignature);

            Assert.Empty(facts.DroppedExtensionCandidates!);
        }
        finally { File.Delete(path); }
    }

    /// <summary>A module whose name is not ASCII still owns the extensions of its own protocols.</summary>
    [SkippableFact]
    public void ExtensionOfOwnProtocol_InAModuleWithANonAsciiName_IsAProtocolExtension()
    {
        var binaryPath = ResolveBinaryOrSkip(nameof(ExtensionOfOwnProtocol_InAModuleWithANonAsciiName_IsAProtocolExtension));
        var path = WriteTempFile(
            "// swift-module-flags: -module-name Kït\n" +
            "public protocol Marker {}\n" +
            "extension Kït.Marker {\n" +
            "  public static func own() -> Swift.Int\n" +
            "}\n");
        try
        {
            var facts = new SwiftSyntaxInterfaceFactsProducer(binaryPath).Produce(path, NullLogger.Instance).Facts;

            Assert.Contains("own", facts.ProtocolExtensionMethods!.SelectMany(p => p.Value).Select(m => m.MethodName));
        }
        finally { File.Delete(path); }
    }

    #endregion

    #region @objc(CustomName) extraction

    [SkippableFact]
    public void ObjCRuntimeName_ExtractsCustomName()
    {
        var binaryPath = ResolveBinaryOrSkip(nameof(ObjCRuntimeName_ExtractsCustomName));
        var path = WriteTempFile(
            "import Foundation\n" +
            "@objc(MOSWidget) public class Widget {\n" +
            "  @objc public init()\n" +
            "}\n");
        try
        {
            var result = new SwiftSyntaxInterfaceFactsProducer(binaryPath).Produce(path, NullLogger.Instance);
            var names = result.Facts.ObjCRuntimeNames;
            Assert.NotNull(names);
            // The Swift source name keys the map; the @objc(...) value is the ObjC runtime name.
            Assert.True(names!.TryGetValue("Widget", out var runtimeName));
            Assert.Equal("MOSWidget", runtimeName);
        }
        finally { File.Delete(path); }
    }

    #endregion

    #region Class inheritance clauses

    /// <summary>
    /// The ABI descriptor omits a class's conformance to a protocol declared in Objective-C, so the
    /// interface's inheritance clause is its only record. Module selectors render as dots, nested
    /// classes key under their parent, and a conformance-only extension records under the extended
    /// type with its module stripped.
    /// </summary>
    [SkippableFact]
    public void ClassInheritedTypes_RecordsClassAndExtensionClauses()
    {
        var binaryPath = ResolveBinaryOrSkip(nameof(ClassInheritedTypes_RecordsClassAndExtensionClauses));
        var path = WriteTempFile(
            "import Foundation\n" +
            "@objc public class Thing : ObjectiveC::NSObject, Foundation::NSCopying {\n" +
            "  @objc public func copy(with zone: ObjectiveC.NSZone? = nil) -> Any\n" +
            "  public class Inner : Foundation.NSObject {\n" +
            "  }\n" +
            "}\n" +
            "extension Kit.Thing : Foundation.NSSecureCoding {}\n" +
            "public struct Plain : Swift.Hashable {\n" +
            "}\n");
        try
        {
            var types = new SwiftSyntaxInterfaceFactsProducer(binaryPath).Produce(path, NullLogger.Instance)
                .Facts.ClassInheritedTypes;
            Assert.NotNull(types);
            Assert.Equal(
                new[] { "ObjectiveC.NSObject", "Foundation.NSCopying", "Foundation.NSSecureCoding" },
                types!["Thing"]);
            Assert.Equal(new[] { "Foundation.NSObject" }, types["Thing.Inner"]);
            // Only classes (and extensions) record; a struct's clause is not this fact's business.
            Assert.False(types.ContainsKey("Plain"));
        }
        finally { File.Delete(path); }
    }

    /// <summary>
    /// Every nominal type's own inheritance clause and every same-module extension clause record with
    /// the condition that guards them: an extension's generic arguments and where clause, or nothing
    /// when the conformance holds for every instantiation. Another module's extension records nothing.
    /// </summary>
    [SkippableFact]
    public void ConformanceClauses_RecordEachClauseWithItsCondition()
    {
        var binaryPath = ResolveBinaryOrSkip(nameof(ConformanceClauses_RecordEachClauseWithItsCondition));
        var path = WriteTempFile(
            "// swift-interface-format-version: 1.0\n" +
            "// swift-module-flags: -target arm64-apple-ios15.0 -module-name Kit\n" +
            "import Dep\n" +
            "public struct Box<T> {\n" +
            "  public struct Inner : Swift.Hashable {\n" +
            "  }\n" +
            "}\n" +
            "extension Kit.Box : Swift.Equatable where T : Swift.Equatable {}\n" +
            "extension Kit.Box : Swift.Encodable, Swift.Decodable {}\n" +
            "public struct Tally<T> : Swift.Equatable, Swift.Codable {\n" +
            "}\n" +
            "extension Dep.Other : Swift.Equatable {}\n");
        try
        {
            var clauses = new SwiftSyntaxInterfaceFactsProducer(binaryPath).Produce(path, NullLogger.Instance)
                .Facts.ConformanceClauses;
            Assert.NotNull(clauses);

            var box = clauses!["Box"];
            var conditional = Assert.Single(box, c => c.InheritedTypes.Contains("Swift.Equatable"));
            Assert.Equal("where T : Swift.Equatable", conditional.Condition);
            var coding = Assert.Single(box, c => c.InheritedTypes.Contains("Swift.Encodable"));
            Assert.Equal(new[] { "Swift.Encodable", "Swift.Decodable" }, coding.InheritedTypes);
            Assert.Equal("", coding.Condition);

            Assert.Equal(new[] { "Swift.Hashable" }, Assert.Single(clauses["Box.Inner"]).InheritedTypes);
            var tally = Assert.Single(clauses["Tally"]);
            Assert.Equal(new[] { "Swift.Equatable", "Swift.Codable" }, tally.InheritedTypes);
            Assert.Equal("", tally.Condition);
            Assert.False(clauses.ContainsKey("Other"));
            Assert.False(clauses.ContainsKey("Dep.Other"));
        }
        finally { File.Delete(path); }
    }

    /// <summary>
    /// A composition entry conforms the type to each of its members, an attributed entry to its base
    /// type, and a suppression to nothing; another shape is kept as written only under a condition. Dropping a composition would lose the condition its members
    /// hold under, so an unconditional clause elsewhere would read as the only one.
    /// </summary>
    [SkippableFact]
    public void ConformanceClauses_RecordEachMemberOfACompositionEntry()
    {
        var binaryPath = ResolveBinaryOrSkip(nameof(ConformanceClauses_RecordEachMemberOfACompositionEntry));
        var path = WriteTempFile(
            "// swift-interface-format-version: 1.0\n" +
            "// swift-module-flags: -target arm64-apple-ios15.0 -module-name Kit\n" +
            "public protocol Tagged : Swift.Encodable {}\n" +
            "public protocol Other {}\n" +
            "public struct Box<T> : ~Swift.Copyable {\n" +
            "}\n" +
            "extension Kit.Box : Kit.Tagged & Kit.Other where T == Swift.Int {}\n" +
            "extension Kit.Box : @unchecked Swift.Sendable {}\n" +
            "extension Kit.Box : (Kit.Other) where T == Swift.String {}\n" +
            "open class Base<T> {\n" +
            "}\n" +
            "open class Sub<T> : Kit.Base<T>, Swift.Sendable {\n" +
            "}\n");
        try
        {
            var clauses = new SwiftSyntaxInterfaceFactsProducer(binaryPath).Produce(path, NullLogger.Instance)
                .Facts.ConformanceClauses;
            Assert.NotNull(clauses);

            var box = clauses!["Box"];
            var conditional = Assert.Single(box, c => c.Condition == "where T == Swift.Int");
            Assert.Equal(new[] { "Kit.Tagged", "Kit.Other" }, conditional.InheritedTypes);
            var sendable = Assert.Single(box, c => c.Condition.Length == 0);
            Assert.Equal(new[] { "Swift.Sendable" }, sendable.InheritedTypes);
            // Under a condition an entry that is not a name is kept as written, so the condition is
            // not lost; in an unconditional clause (a generic superclass) it is dropped.
            var unread = Assert.Single(box, c => c.Condition == "where T == Swift.String");
            Assert.Equal(new[] { "(Kit.Other)" }, unread.InheritedTypes);
            Assert.Equal(new[] { "Swift.Sendable" }, Assert.Single(clauses["Sub"]).InheritedTypes);
        }
        finally { File.Delete(path); }
    }

    /// <summary>
    /// A clause entry that names one of the module's type aliases conforms the type to what the alias
    /// names: Swift prints <c>struct Box&lt;T&gt; : Kit.Persistable</c> for an alias of <c>Codable</c>,
    /// and the conformance check reads only protocol names. An alias of another alias, of a
    /// composition and a conditional clause through an alias resolve the same way; a name that is
    /// not an alias stays as written.
    /// </summary>
    [SkippableFact]
    public void ConformanceClauses_ResolveATypeAliasToWhatItNames()
    {
        var binaryPath = ResolveBinaryOrSkip(nameof(ConformanceClauses_ResolveATypeAliasToWhatItNames));
        var path = WriteTempFile(
            "// swift-interface-format-version: 1.0\n" +
            "// swift-module-flags: -target arm64-apple-ios15.0 -module-name Kit\n" +
            "public typealias Persistable = Swift.Codable\n" +
            "public typealias Stored = Kit.Persistable\n" +
            "public typealias Writable = Swift.Encodable\n" +
            "public typealias Keyed = Swift.Hashable & Swift.Sendable\n" +
            "public protocol Plain {}\n" +
            "public struct Box<T> : Kit.Persistable {\n" +
            "}\n" +
            "public struct Chain<T> : Kit.Stored, Kit.Plain {\n" +
            "}\n" +
            "public struct Pair<T> : Kit.Keyed {\n" +
            "}\n" +
            "public struct Cond<T> {\n" +
            "}\n" +
            "extension Kit.Cond : Kit.Writable where T : Swift.Encodable {}\n");
        try
        {
            var clauses = new SwiftSyntaxInterfaceFactsProducer(binaryPath).Produce(path, NullLogger.Instance)
                .Facts.ConformanceClauses;
            Assert.NotNull(clauses);

            Assert.Equal(new[] { "Swift.Codable" }, Assert.Single(clauses!["Box"]).InheritedTypes);
            Assert.Equal(new[] { "Swift.Codable", "Kit.Plain" }, Assert.Single(clauses["Chain"]).InheritedTypes);
            Assert.Equal(new[] { "Swift.Hashable", "Swift.Sendable" }, Assert.Single(clauses["Pair"]).InheritedTypes);
            var cond = Assert.Single(clauses["Cond"]);
            Assert.Equal(new[] { "Swift.Encodable" }, cond.InheritedTypes);
            Assert.Equal("where T : Swift.Encodable", cond.Condition);
        }
        finally { File.Delete(path); }
    }

    /// <summary>
    /// An extension of another module's same-named type conforms that type, not the local one:
    /// recording it under the stripped name would hand the local class an interface its native
    /// class never adopted.
    /// </summary>
    [SkippableFact]
    public void ClassInheritedTypes_IgnoresAnotherModulesExtension()
    {
        var binaryPath = ResolveBinaryOrSkip(nameof(ClassInheritedTypes_IgnoresAnotherModulesExtension));
        var path = WriteTempFile(
            "// swift-interface-format-version: 1.0\n" +
            "// swift-module-flags: -target arm64-apple-ios15.0 -module-name Kit\n" +
            "import Foundation\n" +
            "import Dep\n" +
            "@objc public class Widget : ObjectiveC.NSObject {\n" +
            "}\n" +
            "extension Dep.Widget : Foundation.NSCopying {}\n" +
            "extension Dep.Widget {\n" +
            "  @objc public class Inner : ObjectiveC.NSObject, Foundation.NSCoding {\n" +
            "  }\n" +
            "}\n" +
            "extension Kit.Widget : Foundation.NSSecureCoding {}\n");
        try
        {
            var types = new SwiftSyntaxInterfaceFactsProducer(binaryPath).Produce(path, NullLogger.Instance)
                .Facts.ClassInheritedTypes;
            Assert.NotNull(types);
            Assert.Equal(new[] { "ObjectiveC.NSObject", "Foundation.NSSecureCoding" }, types!["Widget"]);
            Assert.False(types.ContainsKey("Widget.Inner"));
        }
        finally { File.Delete(path); }
    }

    #endregion

    #region Enum raw values — integer-literal extraction

    /// <summary>
    /// An integer-backed RawRepresentable enum with explicit raw values (e.g. an error-code
    /// enum declaring <c>case wrongPassword = 17009</c>) must surface those Swift raw values
    /// so the lowered C# enum members and the @_cdecl marshalling switches carry the real
    /// value rather than declaration-order ordinals. The walker normalizes hex/octal/binary/
    /// underscored/negative source forms to a base-10 string; a case with no explicit raw
    /// value contributes nothing (the host fills it via Swift's auto-increment rule
    /// downstream). A regression here silently restores the ordinal-instead-of-raw-value bug.
    /// </summary>
    [SkippableFact]
    public void EnumIntegerRawValues_ExtractedAndNormalizedToDecimal()
    {
        var binaryPath = ResolveBinaryOrSkip(nameof(EnumIntegerRawValues_ExtractedAndNormalizedToDecimal));
        var path = WriteTempFile(
            "public enum AuthErrorCode : Swift.Int {\n" +
            "  case wrongPassword = 17009\n" +
            "  case userNotFound = 17011\n" +
            "  case maskHex = 0xFF\n" +
            "  case maskOctal = 0o17\n" +
            "  case maskBinary = 0b101\n" +
            "  case grouped = 1_000\n" +
            "  case negative = -1\n" +
            "  case autoAssigned\n" +
            "}\n");
        try
        {
            var result = new SwiftSyntaxInterfaceFactsProducer(binaryPath).Produce(path, NullLogger.Instance);
            var raw = result.Facts.EnumCaseRawValues;
            Assert.NotNull(raw);
            Assert.Equal("17009", raw!["AuthErrorCode.wrongPassword"]);
            Assert.Equal("17011", raw["AuthErrorCode.userNotFound"]);
            // hex / octal / binary / underscore-grouped / negative source forms all normalize to base-10.
            Assert.Equal("255", raw["AuthErrorCode.maskHex"]);
            Assert.Equal("15", raw["AuthErrorCode.maskOctal"]);
            Assert.Equal("5", raw["AuthErrorCode.maskBinary"]);
            Assert.Equal("1000", raw["AuthErrorCode.grouped"]);
            Assert.Equal("-1", raw["AuthErrorCode.negative"]);
            // A case with no explicit raw value emits no fact.
            Assert.False(raw.ContainsKey("AuthErrorCode.autoAssigned"));
        }
        finally { File.Delete(path); }
    }

    /// <summary>
    /// Cases sharing a base name (<c>case rect(Swift.Int)</c> beside <c>case rect(width: Swift.Int)</c>)
    /// share the fact key <c>Shape.rect</c>, which cannot say which of them a label list belongs to.
    /// The key is left out, so each case keeps the labels its own ABI description prints; recording
    /// the last case's labels gave <c>rect(_:)</c> the label <c>height</c>, and the binding named and
    /// called it as <c>rect(height:)</c>. A base name only one case uses keeps its entry.
    /// </summary>
    [SkippableFact]
    public void EnumCaseLabels_KeySharedByCasesOfOneBaseName_IsLeftOut()
    {
        var binaryPath = ResolveBinaryOrSkip(nameof(EnumCaseLabels_KeySharedByCasesOfOneBaseName_IsLeftOut));
        var path = WriteTempFile(
            "public enum Shape {\n" +
            "  case rect(Swift.Int)\n" +
            "  case rect(width: Swift.Int)\n" +
            "  case rect(height: Swift.Int)\n" +
            "  case circle(radius: Swift.Double), circle(diameter: Swift.Double)\n" +
            "  case point(x: Swift.Int, y: Swift.Int)\n" +
            "}\n");
        try
        {
            var labels = new SwiftSyntaxInterfaceFactsProducer(binaryPath).Produce(path, NullLogger.Instance).Facts.EnumCaseLabels;
            Assert.NotNull(labels);
            Assert.False(labels!.ContainsKey("Shape.rect"));
            Assert.False(labels.ContainsKey("Shape.circle"));
            Assert.Equal(new string?[] { "x", "y" }, labels["Shape.point"]);
        }
        finally { File.Delete(path); }
    }

    #endregion

    #region Availability — protocol requirements without an access modifier (F-2)

    /// <summary>
    /// Protocol requirements carry no <c>public</c>/<c>open</c> modifier (the protocol's
    /// own access controls them), yet their <c>@available</c> annotations must still be
    /// harvested so the lowered C# surfaces the right <c>[SupportedOSPlatform]</c>. This
    /// re-homes the F-2 case from the deleted SwiftInterfaceAccessParserTests onto the
    /// SwiftSyntax host's AvailabilityWalker. A regression here silently detaches platform
    /// gating from protocol members.
    /// </summary>
    [SkippableFact]
    public void Availability_OnProtocolRequirementsWithoutAccessModifier_IsHarvested()
    {
        var annotations = ProduceAvailability(
            "@objc public protocol PaymentDelegate {\n" +
            "  @available(iOS 15.0, *)\n" +
            "  @objc optional func paymentSheetWillPresent()\n" +
            "\n" +
            "  @available(iOS 16.0, *)\n" +
            "  var supportedNetworks: [Swift.Int] { get }\n" +
            "}\n",
            out var path);
        try
        {
            Assert.True(annotations.TryGetValue("PaymentDelegate.paymentSheetWillPresent()", out var methodAnns),
                "A protocol-method @available must be harvested even without a `public` modifier.");
            Assert.Contains(methodAnns!, a => a.Platform == "iOS" && a.IntroducedVersion == "15.0");

            Assert.True(annotations.TryGetValue("PaymentDelegate.supportedNetworks", out var propAnns),
                "A protocol-property @available must be harvested even without a `public` modifier.");
            Assert.Contains(propAnns!, a => a.Platform == "iOS" && a.IntroducedVersion == "16.0");
        }
        finally { File.Delete(path); }
    }

    #endregion

    #region Typed throws — per-method error type extraction

    // Typed refinements share the availability signature normalization, preserve
    // the full owner path, and never broadcast from one overload to its siblings.

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void TypedThrows_OverloadIdentity_IsIndependentOfDeclarationOrder(bool reverse)
    {
        var members = new[]
        {
            "public func run(_ value: Swift.Int32) async throws(Probe.FirstError)",
            "public func run(_ value: Swift.String) async throws(Probe.SecondError)",
            "public func run(_ value: Swift.Bool) async throws",
            "public init(_ value: Swift.Int32) throws(Probe.FirstError)",
            "public init(_ value: Swift.String) throws(Probe.SecondError)"
        };
        if (reverse) Array.Reverse(members);
        var errors = ProduceTypedThrows("public struct Worker {\n" + string.Join("\n", members) + "\n}", out var path);
        try
        {
            Assert.Equal("Probe.FirstError", errors["Worker.run(_:)|Int32"]);
            Assert.Equal("Probe.SecondError", errors["Worker.run(_:)|String"]);
            Assert.Equal("Probe.FirstError", errors["Worker.init(_:)|Int32"]);
            Assert.Equal("Probe.SecondError", errors["Worker.init(_:)|String"]);
            Assert.False(errors.ContainsKey("Worker.run(_:)"));
            Assert.False(errors.ContainsKey("Worker.run(_:)|Bool"));
        }
        finally { File.Delete(path); }
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void TypedThrows_NestedOwnersAndExtensions_DoNotShareLeafIdentity(bool reverse)
    {
        var owners = new[]
        {
            "public enum A { public struct Inner { public func work() throws(Probe.FirstError) } }",
            "public enum B { public struct Inner { public func work() throws(Probe.SecondError) } }",
            "extension Probe.A.Inner { public func extra() throws(Probe.FirstError) }",
            "extension Probe.B.Inner { public func extra() throws(Probe.SecondError) }",
            "public func work() throws(Probe.FreeError)"
        };
        if (reverse) Array.Reverse(owners);
        var errors = ProduceTypedThrows(string.Join("\n", owners), out var path);
        try
        {
            Assert.Equal("Probe.FirstError", errors["A.Inner.work()"]);
            Assert.Equal("Probe.SecondError", errors["B.Inner.work()"]);
            Assert.Equal("Probe.FirstError", errors["A.Inner.extra()"]);
            Assert.Equal("Probe.SecondError", errors["B.Inner.extra()"]);
            Assert.Equal("Probe.FreeError", errors["work()"]);
            Assert.False(errors.ContainsKey("Inner.work()"));
        }
        finally { File.Delete(path); }
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void TypedThrows_ConflictingNormalizedSignatures_OmitRefinement(bool reverse)
    {
        var members = new[]
        {
            "public func run(_ value: A.Value) throws(Probe.FirstError)",
            "public func run(_ value: B.Value) throws"
        };
        if (reverse) Array.Reverse(members);
        var errors = ProduceTypedThrows(string.Join("\n", members) +
            "\npublic func healthy() throws(Probe.FirstError)", out var path);
        try
        {
            Assert.Single(errors);
            Assert.Equal("Probe.FirstError", errors["healthy()"]);
        }
        finally { File.Delete(path); }
    }

    [SkippableFact]
    public void FreeFunction_TypedThrows_KeyedByPrintedName_PreservesQualifiedErrorType()
    {
        var result = interfaces.TypedThrows;
        Assert.Contains(InterfaceFactKind.TypedThrowsErrors, result.CoveredFacts);
        var errors = result.Facts.TypedThrowsErrors;
        Assert.NotNull(errors);
        Assert.True(errors.TryGetValue("parseNumber(_:)", out var errorType),
            "A free function with typed throws keys by its bare printed name.");
        // The fully-qualified error type spelling is preserved verbatim — not stripped to `ParseError`.
        Assert.Equal("SwiftBindingsTestLib.ParseError", errorType);
    }

    [SkippableFact]
    public void InstanceMethod_TypedThrows_KeyedByTypeDotPrintedName()
    {
        var result = interfaces.TypedThrows;
        Assert.Contains(InterfaceFactKind.TypedThrowsErrors, result.CoveredFacts);
        var errors = result.Facts.TypedThrowsErrors;
        Assert.NotNull(errors);
        Assert.True(errors.TryGetValue("TypedThrowingParser.parse(_:)", out var errorType),
            "An instance method keys by the enclosing type's simple name + printed name.");
        Assert.Equal("SwiftBindingsTestLib.ParseError", errorType);
    }

    [SkippableFact]
    public void ExtensionMethod_TypedThrows_KeyedBySimpleExtendedTypeName()
    {
        var result = interfaces.TypedThrows;
        Assert.Contains(InterfaceFactKind.TypedThrowsErrors, result.CoveredFacts);
        var errors = result.Facts.TypedThrowsErrors;
        Assert.NotNull(errors);
        // The module prefix is removed while nested owner components are preserved.
        Assert.True(errors.TryGetValue("NumberBox.validate(_:)", out var errorType),
            "An extension member keys by the extended type's simple (last-component) name.");
        Assert.Equal("SwiftBindingsTestLib.ParseError", errorType);
    }

    [SkippableFact]
    public void UntypedThrowsAndNonThrowing_AreNotExtracted()
    {
        var errors = ProduceTypedThrows(
            "import Swift\n" +
            "public class Mixed {\n" +
            "  public func typed(_ s: Swift.String) throws(SwiftBindingsTestLib.ParseError) -> Swift.Int\n" +
            "  public func untyped(_ s: Swift.String) throws -> Swift.Int\n" +
            "  public func plain(_ s: Swift.String) -> Swift.Int\n" +
            "}\n",
            out var path);
        try
        {
            // Only the `throws(T)` form contributes; untyped `throws` and non-throwing
            // functions never key.
            Assert.True(errors.ContainsKey("Mixed.typed(_:)"), "The typed-throws method is extracted.");
            Assert.False(errors.ContainsKey("Mixed.untyped(_:)"), "An untyped `throws` method must NOT key.");
            Assert.False(errors.ContainsKey("Mixed.plain(_:)"), "A non-throwing method must NOT key.");
        }
        finally { File.Delete(path); }
    }

    [SkippableFact]
    public void MultipleTypedThrowingMethods_AreAllExtracted()
    {
        var result = interfaces.TypedThrows;
        Assert.Contains(InterfaceFactKind.TypedThrowsErrors, result.CoveredFacts);
        var errors = result.Facts.TypedThrowsErrors;
        Assert.NotNull(errors);
        Assert.Equal("SwiftBindingsTestLib.EncodeError", Assert.Contains("Codec.encode(_:)", errors));
        Assert.Equal("SwiftBindingsTestLib.DecodeError", Assert.Contains("Codec.decode(_:)", errors));
    }

    // The four guards below re-home the structural-immunity coverage that the deleted
    // SwiftInterfaceTypedThrowsTests held over the retired regex producer. The host reads
    // ONLY a function's own effect-specifier throws clause (ThrowsWalker.extractTypedThrows),
    // so the misattribution shapes that defeated a text-scanning regex (a `throws` token
    // inside a string literal; a `throws` in the RETURN type of a returned closure;
    // multi-line signatures) cannot key here. These pin that structurally.

    [SkippableFact]
    public void ThrowsKeywordInsideStringLiteral_IsNotMisattributed()
    {
        var errors = ProduceTypedThrows(
            "import Swift\n" +
            "public func real(_ s: Swift.String) throws(SwiftBindingsTestLib.ParseError) -> Swift.Int\n" +
            "public func describe(_ s: Swift.String = \"throws(SwiftBindingsTestLib.NotReal)\") -> Swift.String\n",
            out var path);
        try
        {
            // Positive control: the genuine typed-throws function still keys, proving the
            // walker ran and the negative below is real absence, not a wholesale parse miss.
            Assert.True(errors.ContainsKey("real(_:)"), "The genuine typed-throws function keys (positive control).");
            Assert.False(errors.ContainsKey("describe(_:)"),
                "A `throws(...)` spelled inside a string-literal default value is not an effect specifier and must NOT key.");
        }
        finally { File.Delete(path); }
    }

    [SkippableFact]
    public void NonThrowingFunctionReturningThrowingClosure_IsNotMisattributed()
    {
        var errors = ProduceTypedThrows(
            "import Swift\n" +
            "public func makeHandler() -> (Swift.Int) throws -> Swift.Void\n" +
            "public func makeParenHandler() -> ((Swift.Int) throws -> Swift.Void)\n",
            out var path);
        try
        {
            // The `throws` lives in the return-type syntax, not the function's own effect
            // specifier — including when the closure type is extra-parenthesized.
            Assert.False(errors.ContainsKey("makeHandler()"),
                "A returned throwing closure is not the function's own typed-throws.");
            Assert.False(errors.ContainsKey("makeParenHandler()"),
                "Parenthesizing the returned throwing-closure type does not change that.");
        }
        finally { File.Delete(path); }
    }

    [SkippableFact]
    public void TypedThrowingFunctionReturningThrowingClosure_ExtractsOwnErrorOnly()
    {
        var errors = ProduceTypedThrows(
            "import Swift\n" +
            "public func makeHandler() throws(SwiftBindingsTestLib.ParseError) -> (Swift.Int) throws -> Swift.Void\n",
            out var path);
        try
        {
            // The function's own `throws(ParseError)` is extracted; the closure's untyped
            // `throws` in the return type must not perturb the error type.
            Assert.Equal("SwiftBindingsTestLib.ParseError", Assert.Contains("makeHandler()", errors));
        }
        finally { File.Delete(path); }
    }

    [SkippableFact]
    public void MultiLineSignatureAndAsyncExtension_TypedThrows_AreExtracted()
    {
        // A signature split across lines, and an `async throws(T)` extension member, both
        // key — the structured walker is neither line- nor async-sensitive for extraction.
        var result = interfaces.TypedThrows;
        Assert.Contains(InterfaceFactKind.TypedThrowsErrors, result.CoveredFacts);
        var errors = result.Facts.TypedThrowsErrors;
        Assert.NotNull(errors);
        Assert.Equal("SwiftBindingsTestLib.ParseError", Assert.Contains("transform(_:)", errors));
        Assert.Equal("SwiftBindingsTestLib.ParseError", Assert.Contains("NumberBox.validateAsync(_:)", errors));
    }

    #endregion

    #region Async accessors

    /// <summary>
    /// The swiftinterface is the only async-accessor oracle that does not depend on the TBD:
    /// the ABI JSON carries no async flag on accessor nodes and an async getter's mangled
    /// name is a plain <c>…vg</c>, so without this fact a library whose TBD symbol set is
    /// empty or unreadable emits every <c>get async</c> property as a synchronous one.
    ///
    /// Key shape is the full nested chain with the module prefix stripped, matching
    /// <c>SwiftABIParser.BuildTypeQualifiedPath</c>; a member declared in an
    /// <c>extension Mod.Outer.Inner</c> keys off the extension target with only its FIRST
    /// dot segment stripped, which a two-segment target cannot tell apart from a last-dot
    /// reading — hence the three-segment extension below. Only the <c>get</c> accessor's
    /// <c>async</c> specifier counts — a plain <c>{ get }</c>, and a <c>{ get throws }</c>
    /// without <c>async</c>, must stay absent.
    /// </summary>
    [SkippableFact]
    public void AsyncAccessors_ExtractedWithFullyQualifiedKeys()
    {
        var result = interfaces.AsyncAccessors;
        Assert.Contains(InterfaceFactKind.AsyncAccessorMembers, result.CoveredFacts);

        var members = result.Facts.AsyncAccessorMembers;
        Assert.NotNull(members);

        Assert.Contains("Analyzer.subjects", members!);
        Assert.Contains("Analyzer.Subject.image", members!);
        Assert.Contains("Analyzer.extended", members!);
        Assert.Contains("topLevelAsync", members!);

        // Only the module segment comes off the extension target: a last-dot reading
        // would key this "Subject.extra", which no BuildTypeQualifiedPath ever produces.
        Assert.Contains("Analyzer.Subject.extra", members!);
        Assert.DoesNotContain("Subject.extra", members!);

        Assert.DoesNotContain("Analyzer.plain", members!);
        Assert.DoesNotContain("Analyzer.checked", members!);
    }

    /// <summary>
    /// A type may declare a <c>static</c> and an instance property of the same name, and the
    /// ABI exports a separate getter for each. Their keys must not collide: an unprefixed key
    /// for an async <c>static var value</c> would also name the synchronous instance
    /// <c>var value</c>, projecting a plain property as a Task-returning method and dropping
    /// its setter. Backticks come off both type and member names, because the ABI parser's half
    /// of the key carries the bare identifier.
    /// </summary>
    [SkippableFact]
    public void AsyncAccessors_SeparateStaticAndEscapedNamespaces()
    {
        var result = interfaces.AsyncAccessors;
        var members = result.Facts.AsyncAccessorMembers;
        Assert.NotNull(members);

        Assert.Contains("static Holder.value", members!);
        Assert.DoesNotContain("Holder.value", members!);

        Assert.Contains("Holder.switch", members!);
        Assert.Contains("class.thing", members!);
    }

    /// <summary>
    /// Subscripts are keyed by their printed spelling — a parameter contributes its external label
    /// only when it has one, <c>_</c> otherwise — so the key matches the ABI JSON's
    /// <c>printedName</c> as-is. A type-level subscript takes the <c>static</c> prefix, a protocol
    /// requirement (which carries no access modifier) is still collected, an extension member is
    /// keyed under the extended type, and a synchronous subscript contributes nothing.
    /// </summary>
    [SkippableFact]
    public void AsyncAccessors_SubscriptKeys()
    {
        var result = interfaces.AsyncAccessors;
        var members = result.Facts.AsyncAccessorMembers;
        Assert.NotNull(members);

        Assert.Contains("Table.subscript(_:)", members!);
        Assert.Contains("Table.subscript(named:)", members!);
        Assert.Contains("static Table.subscript(_:)", members!);
        Assert.Contains("Table.Row.subscript(_:)", members!);
        Assert.Contains("Source.subscript(_:)", members!);
        Assert.Contains("Table.subscript(at:and:)", members!);

        Assert.DoesNotContain("Table.subscript(_:_:)", members!);
        Assert.DoesNotContain("Table.subscript(index:)", members!);
    }

    #endregion

    /// <summary>
    /// A case's associated-value defaults are recorded like a function's parameter defaults,
    /// keyed by the case's labelled name under its type chain, with null for a value without a
    /// default. Cases that share a base name stay apart, every element of a grouped case
    /// declaration contributes, and a case with no default records nothing.
    /// </summary>
    [SkippableFact]
    public void EnumCaseDefaults_KeyedByLabelledCaseName()
    {
        var binaryPath = ResolveBinaryOrSkip(nameof(EnumCaseDefaults_KeyedByLabelledCaseName));
        var path = WriteTempFile("""
            // swift-module-flags: -module-name Kit
            public enum Event {
              case setup(currency: Swift.String = "usd", amount: Swift.Int = 100)
              case setup(code: Swift.Int)
              case stamped(label: Swift.String, stamp: Swift.Int = Kit.Event.defaultStamp)
              case pair(Swift.Int = 1, Swift.Int), seeded(value: Swift.Int = seed())
              case plain(Swift.Int)
              case message(value: Swift.Int = 1)
              public static func message(value: Swift.Int8 = 2) -> Swift.Int
              public struct Inner {
                public enum Mode {
                  case scaled(by: Swift.Double = .zero)
                }
              }
            }
            """);
        try
        {
            var defaults = new SwiftSyntaxInterfaceFactsProducer(binaryPath).Produce(path, NullLogger.Instance)
                .Facts.DefaultParameterValues!;
            Assert.Equal(new[] { "\"usd\"", "100" }, defaults["Event.case setup(currency:amount:)"]);
            Assert.False(defaults.ContainsKey("Event.case setup(code:)"));
            Assert.Equal(new string?[] { null, "Kit.Event.defaultStamp" }, defaults["Event.case stamped(label:stamp:)"]);
            Assert.Equal(new string?[] { "1", null }, defaults["Event.case pair(_:_:)"]);
            Assert.Equal(new[] { "seed()" }, defaults["Event.case seeded(value:)"]);
            Assert.False(defaults.ContainsKey("Event.case plain(_:)"));
            Assert.Equal(new[] { ".zero" }, defaults["Event.Inner.Mode.case scaled(by:)"]);
            // A case and a function sharing a labelled name keep their own defaults.
            Assert.Equal(new[] { "1" }, defaults["Event.case message(value:)"]);
            Assert.Equal(new[] { "2" }, defaults["Event.message(value:)"]);
        }
        finally
        {
            File.Delete(path);
        }
    }

    public sealed class CompatibleInterfaces
    {
        private readonly Lazy<ProducerResult> _typedThrows = new(() => Parse("""
            import Swift
            public func parseNumber(_ s: Swift.String) throws(SwiftBindingsTestLib.ParseError) -> Swift.Int
            public class TypedThrowingParser {
              public func parse(_ s: Swift.String) throws(SwiftBindingsTestLib.ParseError) -> Swift.Int
            }
            public enum Codec {
              public func encode(_ s: Swift.String) throws(SwiftBindingsTestLib.EncodeError) -> Swift.Int
              public func decode(_ n: Swift.Int) throws(SwiftBindingsTestLib.DecodeError) -> Swift.String
            }
            public func transform(
              _ input: Swift.String
            ) throws(SwiftBindingsTestLib.ParseError) -> Swift.Int
            extension SwiftBindingsTestLib.NumberBox {
              public func validate(_ x: Swift.Int) throws(SwiftBindingsTestLib.ParseError)
              public func validateAsync(_ x: Swift.Int) async throws(SwiftBindingsTestLib.ParseError) -> Swift.Int
            }
            """, nameof(TypedThrows)));

        internal ProducerResult TypedThrows => _typedThrows.Value;

        private readonly Lazy<ProducerResult> _asyncAccessors = new(() => Parse("""
            import Swift
            public class Analyzer {
              public var subjects: Swift.Int32 {
                get async
              }
              public var plain: Swift.Int32 {
                get
              }
              public var checked: Swift.Int32 {
                get throws
              }
              public struct Subject {
                public var image: Swift.String {
                  get async throws
                }
              }
            }
            extension TestModule.Analyzer {
              public var extended: Swift.String {
                get async
              }
            }
            extension TestModule.Analyzer.Subject {
              public var extra: Swift.String {
                get async
              }
            }
            public var topLevelAsync: Swift.Int32 {
              get async
            }
            public struct Holder {
              public static var value: Swift.Int32 {
                get async
              }
              public var value: Swift.Int32 {
                get
              }
              public var `switch`: Swift.Int32 {
                get async
              }
            }
            public struct `class` {
              public var thing: Swift.Int32 {
                get async
              }
            }
            public struct Table {
              public subscript(index: Swift.Int32) -> Swift.Int32 {
                get async
              }
              public subscript(named name: Swift.String) -> Swift.Int32 {
                get async throws
              }
              public static subscript(_ index: Swift.Int32) -> Swift.Int32 {
                get async
              }
              public subscript(row: Swift.Int32, column: Swift.Int32) -> Swift.Int32 {
                get
                set
              }
              public struct Row {
                public subscript(index: Swift.Int32) -> Swift.Int32 {
                  get async
                }
              }
            }
            public protocol Source {
              subscript(offset: Swift.Int32) -> Swift.Int32 { get async }
            }
            extension Table {
              public subscript(at a: Swift.Int32, and b: Swift.Int32) -> Swift.Int32 {
                get async
              }
            }
            """, nameof(AsyncAccessors)));

        internal ProducerResult AsyncAccessors => _asyncAccessors.Value;

        private static ProducerResult Parse(string source, string label)
        {
            var binaryPath = ResolveBinaryOrSkip(label);
            var path = WriteTempFile(source);
            try
            {
                return new SwiftSyntaxInterfaceFactsProducer(binaryPath).Produce(path, NullLogger.Instance);
            }
            finally { File.Delete(path); }
        }
    }

    #region Initializer failability — init! versus init?

    [SkippableFact]
    public void ImplicitlyUnwrappedInitializers_RecordsInitBangOnly()
    {
        var binaryPath = ResolveBinaryOrSkip(nameof(ImplicitlyUnwrappedInitializers_RecordsInitBangOnly));
        var source = """
            // swift-module-flags: -module-name Kit
            open class Base {
              public init!(bang: Swift.Int)
              public init?(question: Swift.Int)
              public init(plain: Swift.Int)
              open class Inner {
                public init!(nested: Swift.String)
              }
            }
            extension Base {
              public convenience init!(fromExtension: Swift.Double)
            }
            public struct Value {
              public init!(raw: Swift.Int)
            }
            """;
        var path = WriteTempFile(source);
        try
        {
            var result = new SwiftSyntaxInterfaceFactsProducer(binaryPath).Produce(path, NullLogger.Instance);
            Assert.Contains(InterfaceFactKind.ImplicitlyUnwrappedInitializers, result.CoveredFacts);
            var keys = result.Facts.ImplicitlyUnwrappedInitializers!;
            Assert.Contains("Base.init(bang:)", keys);
            Assert.Contains("Base.Inner.init(nested:)", keys);
            Assert.Contains("Base.init(fromExtension:)", keys);
            Assert.Contains("Value.init(raw:)", keys);
            Assert.DoesNotContain("Base.init(question:)", keys);
            Assert.DoesNotContain("Base.init(plain:)", keys);
        }
        finally { File.Delete(path); }
    }

    [SkippableFact]
    public void ImplicitlyUnwrappedInitializers_OverloadsThatDisagree_KeyBySignature()
    {
        var binaryPath = ResolveBinaryOrSkip(nameof(ImplicitlyUnwrappedInitializers_OverloadsThatDisagree_KeyBySignature));
        var source = """
            // swift-module-flags: -module-name Kit
            open class Base {
              public init!(value: Swift.Int)
              public init?(value: Swift.String)
            }
            """;
        var path = WriteTempFile(source);
        try
        {
            var keys = new SwiftSyntaxInterfaceFactsProducer(binaryPath).Produce(path, NullLogger.Instance)
                .Facts.ImplicitlyUnwrappedInitializers!;
            // The bare key would claim the init? overload too, so only the signature-keyed fact appears.
            Assert.DoesNotContain("Base.init(value:)", keys);
            Assert.Single(keys, k => k.StartsWith("Base.init(value:)|", StringComparison.Ordinal) && k.Contains("Int"));
        }
        finally { File.Delete(path); }
    }

    [SkippableFact]
    public void ImplicitlyUnwrappedInitializers_InOutAndAsyncOverloads_KeepTheirOwnKeys()
    {
        var binaryPath = ResolveBinaryOrSkip(nameof(ImplicitlyUnwrappedInitializers_InOutAndAsyncOverloads_KeepTheirOwnKeys));
        // Swift overloads on `inout` and on `async`; each pair's `init!` must not be withheld by its
        // `init?` sibling, nor claim it.
        var source = """
            // swift-module-flags: -module-name Kit
            open class Base {
              public init!(value: inout Swift.Int)
              public init?(value: Swift.Int)
              public init!(name: Swift.String) async
              public init?(name: Swift.String)
            }
            """;
        var path = WriteTempFile(source);
        try
        {
            var keys = new SwiftSyntaxInterfaceFactsProducer(binaryPath).Produce(path, NullLogger.Instance)
                .Facts.ImplicitlyUnwrappedInitializers!;
            Assert.Equal(2, keys.Count);
            Assert.Single(keys, k => k.StartsWith("Base.init(value:)|inout ", StringComparison.Ordinal));
            Assert.Single(keys, k => k.StartsWith("Base.init(name:)|", StringComparison.Ordinal));
        }
        finally { File.Delete(path); }
    }

    #endregion

    #region Open declarations — the interface's `open` modifier

    [SkippableFact]
    public void OpenDeclarations_RecordsOpenClassesAndClassMembersOnly()
    {
        var binaryPath = ResolveBinaryOrSkip(nameof(OpenDeclarations_RecordsOpenClassesAndClassMembersOnly));
        var source = """
            // swift-module-flags: -module-name Kit
            open class Base {
              open func speak()
              public func hash(into hasher: inout Swift.Hasher)
              open var name: Swift.String { get set }
              public var count: Swift.Int { get set }
              open var a: Swift.Int, b: Swift.Int
              open class func make() -> Kit.Base
              public static func shared() -> Kit.Base
              open subscript(index: Swift.Int) -> Swift.Int { get set }
              public subscript(key key: Swift.String) -> Swift.Int { get }
              open init()
              open class Inner {
                open func run()
              }
              public class Sealed {
                public func run()
              }
            }
            public class Plain {
              public func speak()
            }
            open class Derived : Kit.Base {
              override public func speak()
              override open var name: Swift.String { get set }
            }
            extension Kit.Base {
              @objc open func fromExtension()
              open class Nested {}
            }
            public struct Value {
              public func speak()
            }
            """;
        var path = WriteTempFile(source);
        try
        {
            var result = new SwiftSyntaxInterfaceFactsProducer(binaryPath).Produce(path, NullLogger.Instance);
            Assert.Contains(InterfaceFactKind.OpenDeclarations, result.CoveredFacts);
            var keys = result.Facts.OpenDeclarations!;
            Assert.Equal(
                new[]
                {
                    "Base", "Base.Inner", "Base.Inner.run()", "Base.Nested", "Base.a", "Base.b", "Base.name",
                    "Base.speak()", "Base.subscript(_:)", "Derived", "Derived.name", "static Base.make()",
                },
                keys.OrderBy(k => k, StringComparer.Ordinal));
        }
        finally { File.Delete(path); }
    }

    [SkippableFact]
    public void OpenDeclarations_OverloadsThatDisagree_KeyBySignature()
    {
        var binaryPath = ResolveBinaryOrSkip(nameof(OpenDeclarations_OverloadsThatDisagree_KeyBySignature));
        var source = """
            // swift-module-flags: -module-name Kit
            open class Base {
              open func take(_ value: Swift.Int)
              public func take(_ value: Swift.String)
              open func both(_ value: Swift.Int)
              open func both(_ value: Swift.String)
              open subscript(_ i: Swift.Int) -> Swift.Int { get }
              public subscript(_ s: Swift.String) -> Swift.Int { get }
            }
            """;
        var path = WriteTempFile(source);
        try
        {
            var keys = new SwiftSyntaxInterfaceFactsProducer(binaryPath).Produce(path, NullLogger.Instance)
                .Facts.OpenDeclarations!;
            // The bare key would claim the public overload too, so only the open one's signature appears.
            Assert.DoesNotContain("Base.take(_:)", keys);
            Assert.Single(keys, k => k.StartsWith("Base.take(_:)|", StringComparison.Ordinal) && k.Contains("Int"));
            Assert.DoesNotContain(keys, k => k.StartsWith("Base.take(_:)|", StringComparison.Ordinal) && k.Contains("String"));
            Assert.Contains("Base.both(_:)", keys);
            // Subscripts are keyed by labels alone; one public sibling leaves the key out.
            Assert.DoesNotContain(keys, k => k.StartsWith("Base.subscript", StringComparison.Ordinal));
        }
        finally { File.Delete(path); }
    }

    #endregion

    #region Helpers

    /// <summary>
    /// Run the SwiftSyntax producer over <paramref name="swiftInterface"/> and return the
    /// selected position dictionary. Writes the interface to a temp file whose path is
    /// returned via <paramref name="path"/> so callers can assert <c>FilePath</c> and clean up.
    /// </summary>
    private static Dictionary<string, SourcePosition> ProducePositions(
        string swiftInterface,
        Func<PartialSwiftInterfaceFacts, Dictionary<string, SourcePosition>?> selector,
        out string path)
    {
        var binaryPath = ResolveBinaryOrSkip("Provenance");
        path = WriteTempFile(swiftInterface);
        var result = new SwiftSyntaxInterfaceFactsProducer(binaryPath).Produce(path, NullLogger.Instance);
        var positions = selector(result.Facts);
        Assert.NotNull(positions);
        return positions!;
    }

    /// <summary>
    /// Run the SwiftSyntax producer over <paramref name="swiftInterface"/> and return the
    /// extracted typed-throws map (method identity -> error type spelling). Asserts the
    /// fact is covered and non-null, matching the host's contract for a parsed file.
    /// </summary>
    private static Dictionary<string, string> ProduceTypedThrows(string swiftInterface, out string path)
    {
        var binaryPath = ResolveBinaryOrSkip("TypedThrows");
        path = WriteTempFile(swiftInterface);
        var result = new SwiftSyntaxInterfaceFactsProducer(binaryPath).Produce(path, NullLogger.Instance);
        Assert.Contains(InterfaceFactKind.TypedThrowsErrors, result.CoveredFacts);
        var errors = result.Facts.TypedThrowsErrors;
        Assert.NotNull(errors);
        return errors!;
    }

    /// <summary>
    /// Run the SwiftSyntax producer over <paramref name="swiftInterface"/> and return the
    /// extracted availability map (member identity -> annotation list).
    /// </summary>
    private static Dictionary<string, List<AvailabilityAnnotation>> ProduceAvailability(
        string swiftInterface, out string path)
    {
        var binaryPath = ResolveBinaryOrSkip("Availability");
        path = WriteTempFile(swiftInterface);
        var result = new SwiftSyntaxInterfaceFactsProducer(binaryPath).Produce(path, NullLogger.Instance);
        Assert.Contains(InterfaceFactKind.AvailabilityAnnotations, result.CoveredFacts);
        var annotations = result.Facts.AvailabilityAnnotations;
        Assert.NotNull(annotations);
        return annotations!;
    }

    private static string ResolveBinaryOrSkip(string label)
    {
        var path = SwiftSyntaxInterfaceFactsProducer.TryLocateBinary();
        // Xunit.Skip.IfNot from Xunit.SkippableFact: marks the [SkippableFact] as Skipped
        // (not Failed) when the precondition isn't met.
        Xunit.Skip.IfNot(path is not null && File.Exists(path),
            $"[{label}] SwiftInterfaceParser binary not found. Run `nuke compile` " +
            "(or set SWIFT_INTERFACE_PARSER_PATH) and re-run tests.");
        return path!;
    }

    private static string WriteTempFile(string content)
    {
        var path = Path.Combine(Path.GetTempPath(), $"SwiftSyntaxProducer-{Guid.NewGuid()}.swiftinterface");
        File.WriteAllText(path, content);
        return path;
    }

    #endregion
}
