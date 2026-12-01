// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System.Reflection;
using BindingsGeneration.Demangling;
using BindingsGeneration.Producers;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json;
using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// Per-parameter swiftinterface facts (internal parameter names, default values) of overloads that
/// share their argument labels. The producer keys these facts by the member's labels, so
/// <c>f(_ a: Int, _ s: any P)</c> and <c>f(_ b: Int, _ c: () -&gt; Int)</c> share the key
/// <c>Box.f(_:_:)</c> and the last declaration's values used to reach both overloads: the first took
/// the second's parameter names. The producer now adds a <c>key|signature</c> entry per overload of
/// such a family, and the ABI parser reads that entry before the label-only one.
/// </summary>
public class OverloadParameterFactsTests
{
    [Fact]
    public void EachOverloadTakesItsOwnParameterNamesAndDefaults()
    {
        var result = Parse(SwiftInterfaceFacts.Empty with
        {
            ParameterNames = new Dictionary<string, List<string>>
            {
                ["Worker.work(_:)"] = new() { "last" },
                [Refined("Worker.work(_:)", "Swift.Int32")] = new() { "number" },
                [Refined("Worker.work(_:)", "Swift.String")] = new() { "text" },
            },
            DefaultParameterValues = new Dictionary<string, List<string>>
            {
                ["Worker.work(_:)"] = new() { "\"text\"" },
                [Refined("Worker.work(_:)", "Swift.Int32")] = new() { "7" },
                [Refined("Worker.work(_:)", "Swift.String")] = new() { "\"text\"" },
            },
        }, hasDefaultArg: true);

        Assert.Equal("number", Overload(result, "Swift.Int32").CSSignature[1].PrivateName);
        Assert.Equal("text", Overload(result, "Swift.String").CSSignature[1].PrivateName);
        Assert.Equal("7", Overload(result, "Swift.Int32").CSSignature[1].SwiftDefaultExpression);
        Assert.Equal("\"text\"", Overload(result, "Swift.String").CSSignature[1].SwiftDefaultExpression);
    }

    [Fact]
    public void AnOverloadWithNoEntryOfItsOwnNeverTakesASiblingsFacts()
    {
        // The producer refined `work(_:)`, but recorded nothing under the Bool overload's signature:
        // its parameter was spelled differently in the interface (through a typealias, say), or two
        // declarations sharing its signature disagreed. The label-only entry holds the last
        // declaration's values, which belong to a sibling, so the overload takes no name and no
        // default from it: the parameter keeps its argument label.
        var result = Parse(SwiftInterfaceFacts.Empty with
        {
            ParameterNames = new Dictionary<string, List<string>>
            {
                ["Worker.work(_:)"] = new() { "text" },
                [Refined("Worker.work(_:)", "Swift.Int32")] = new() { "number" },
                [Refined("Worker.work(_:)", "Swift.String")] = new() { "text" },
            },
            DefaultParameterValues = new Dictionary<string, List<string>>
            {
                ["Worker.work(_:)"] = new() { "\"text\"" },
                [Refined("Worker.work(_:)", "Swift.Int32")] = new() { "7" },
                [Refined("Worker.work(_:)", "Swift.String")] = new() { "\"text\"" },
            },
        }, hasDefaultArg: true);

        var unrefined = Overload(result, "Swift.Bool").CSSignature[1];
        Assert.Equal(string.Empty, unrefined.PrivateName);
        Assert.Null(unrefined.SwiftDefaultExpression);
        Assert.Equal("text", Overload(result, "Swift.String").CSSignature[1].PrivateName);
    }

    [Fact]
    public void AnOverloadWithNoEntryOfItsOwnReadsTheLabelOnlyEntryWhenTheFamilyAgrees()
    {
        // Every overload the producer refined uses the same names and default, so the label-only
        // entry (the last declaration's) is the family's: an overload whose signature the ABI spells
        // differently (a rescued reduced form, a specialization) still takes it.
        var result = Parse(SwiftInterfaceFacts.Empty with
        {
            ParameterNames = new Dictionary<string, List<string>>
            {
                ["Worker.work(_:)"] = new() { "tip" },
                [Refined("Worker.work(_:)", "Swift.Int32")] = new() { "tip" },
                [Refined("Worker.work(_:)", "Swift.String")] = new() { "tip" },
            },
            DefaultParameterValues = new Dictionary<string, List<string>>
            {
                ["Worker.work(_:)"] = new() { "nil" },
                [Refined("Worker.work(_:)", "Swift.Int32")] = new() { "nil" },
                [Refined("Worker.work(_:)", "Swift.String")] = new() { "nil" },
            },
        }, hasDefaultArg: true);

        Assert.Equal("tip", Overload(result, "Swift.Bool").CSSignature[1].PrivateName);
        Assert.Equal("nil", Overload(result, "Swift.Bool").CSSignature[1].SwiftDefaultExpression);
    }

    [Fact]
    public void AnOverloadOfAFamilyTheProducerMarkedAmbiguousTakesNoLabelOnlyFacts()
    {
        // Two declarations shared the Bool overload's signature with different facts (overloads that
        // differ only in a where clause, or an alias of one type spelled like another type), so the
        // producer recorded neither and marked the family. The entries it did record agree with the
        // label-only one, which still holds only the last declaration's values.
        var result = Parse(SwiftInterfaceFacts.Empty with
        {
            ParameterNames = new Dictionary<string, List<string>>
            {
                ["Worker.work(_:)"] = new() { "text" },
                [Refined("Worker.work(_:)", "Swift.String")] = new() { "text" },
                [MemberSignatureNormalizer.ComposeKey("Worker.work(_:)", MemberSignatureNormalizer.AmbiguousFamilySignature)] = new() { "flag" },
            },
            DefaultParameterValues = new Dictionary<string, List<string>>
            {
                ["Worker.work(_:)"] = new() { "\"text\"" },
                [Refined("Worker.work(_:)", "Swift.String")] = new() { "\"text\"" },
                [MemberSignatureNormalizer.ComposeKey("Worker.work(_:)", MemberSignatureNormalizer.AmbiguousFamilySignature)] = new() { "true" },
            },
        }, hasDefaultArg: true);

        var unplaced = Overload(result, "Swift.Bool").CSSignature[1];
        Assert.Equal(string.Empty, unplaced.PrivateName);
        Assert.Null(unplaced.SwiftDefaultExpression);
        Assert.Equal("text", Overload(result, "Swift.String").CSSignature[1].PrivateName);
    }

    [Fact]
    public void AnOverloadOfAnAmbiguousFamilyTakesTheNamesEveryOverloadAgreesOn()
    {
        // Two declarations shared the Bool overload's signature with different defaults (overloads
        // that differ only in a where clause), so the producer marked the family. Every overload
        // names its parameter `value`, which the marker carries, so the Bool overload takes that
        // name; the defaults disagree, so it takes no default. Per position, a name differing
        // anywhere in the family is empty in the marker and the parameter keeps its label (the
        // overload above whose marker names `flag` against the others' `text` keeps it too).
        var marker = MemberSignatureNormalizer.ComposeKey("Worker.work(_:)", MemberSignatureNormalizer.AmbiguousFamilySignature);
        var result = Parse(SwiftInterfaceFacts.Empty with
        {
            ParameterNames = new Dictionary<string, List<string>>
            {
                ["Worker.work(_:)"] = new() { "value" },
                [Refined("Worker.work(_:)", "Swift.String")] = new() { "value" },
                [marker] = new() { "value" },
            },
            DefaultParameterValues = new Dictionary<string, List<string>>
            {
                ["Worker.work(_:)"] = new() { "\"text\"" },
                [Refined("Worker.work(_:)", "Swift.String")] = new() { "\"text\"" },
                [marker] = new() { "true" },
            },
        }, hasDefaultArg: true);

        var unplaced = Overload(result, "Swift.Bool").CSSignature[1];
        Assert.Equal("value", unplaced.PrivateName);
        Assert.Null(unplaced.SwiftDefaultExpression);
    }

    [Fact]
    public void AnOverloadWhoseSignatureIsEmptyTakesNoFactsFromAFamilyThatDisagrees()
    {
        // A parameter type the signature cannot spell leaves the overload an empty signature, which
        // composes to the label-only key itself; that entry belongs to the last declaration only.
        var defaults = new Dictionary<string, List<string>>
        {
            ["Worker.work(_:)"] = new() { "true" },
            [Refined("Worker.work(_:)", "Swift.String")] = new() { "\"text\"" },
            [Refined("Worker.work(_:)", "Swift.Bool")] = new() { "true" },
        };
        var agreeing = new Dictionary<string, List<string>> { ["Worker.work(_:)"] = new() { "1" } };

        Assert.False(SwiftABIParser.TryGetOverloadFact(defaults, "Worker.work(_:)", "", out _));
        Assert.True(SwiftABIParser.TryGetOverloadFact(agreeing, "Worker.work(_:)", "", out var value));
        Assert.Equal("1", Assert.Single(value));
    }

    [Fact]
    public void AnOverloadReadsTheEntryOfItsOwnGenericRequirementsFirst()
    {
        // Two overloads share the parameter-type signature `D` and differ only in a where clause, so
        // the producer entered each under its requirements and recorded nothing under `D` alone.
        var family = "Signer.signature(for:)";
        var facts = new Dictionary<string, List<string>>
        {
            [family] = new() { "digest" },
            [MemberSignatureNormalizer.ComposeKey(family, MemberSignatureNormalizer.WithRequirements("D", "D:DataProtocol"))] = new() { "data" },
            [MemberSignatureNormalizer.ComposeKey(family, MemberSignatureNormalizer.WithRequirements("D", "D:Digest"))] = new() { "digest" },
        };

        Assert.True(SwiftABIParser.TryGetOverloadFact(facts, family, "D", out var data,
            MemberSignatureNormalizer.WithRequirements("D", "D:DataProtocol")));
        Assert.Equal(new[] { "data" }, data);
        Assert.True(SwiftABIParser.TryGetOverloadFact(facts, family, "D", out var digest,
            MemberSignatureNormalizer.WithRequirements("D", "D:Digest")));
        Assert.Equal(new[] { "digest" }, digest);
        // Requirements the producer did not record (a constraint the ABI adds or minimizes away) find
        // no entry, and the family's overloads disagree, so the label-only entry is not read either.
        Assert.False(SwiftABIParser.TryGetOverloadFact(facts, family, "D", out _,
            MemberSignatureNormalizer.WithRequirements("D", "D:Digest,D:Sendable")));
    }

    [Theory]
    // No generic signature, or one that adds nothing below the enclosing context: no requirement.
    [InlineData(null, null, -1, "")]
    [InlineData("<τ_0_0 where τ_0_0 : Kit.P>", "<T where T : Kit.P>", 0, "")]
    // An opaque (`some P`) parameter has no source name, and the interface's generic clause omits it.
    [InlineData("<τ_0_0, τ_0_1 where τ_0_0 : Kit.P, τ_0_1 : Kit.Q>", "<D where D : Kit.P>", -1, "D:P")]
    // The enclosing type's requirements belong to the type.
    [InlineData("<τ_0_0, τ_1_0 where τ_0_0 : Kit.H, τ_1_0 : Foundation.DataProtocol>", "<H, D where H : Kit.H, D : Foundation.DataProtocol>", 0, "D:DataProtocol")]
    // Sorted ordinally; a same-type requirement keeps its subject's path and normalizes its type.
    [InlineData("<τ_0_0 where τ_0_0 : Swift.RandomAccessCollection, τ_0_0.Element == Swift.UInt8>", "<B where B : Swift.RandomAccessCollection, B.Element == Swift.UInt8>", -1, "B.Element==UInt8,B:RandomAccessCollection")]
    // Not in depth-and-index spelling (a protocol scope of a dump): cannot be rebuilt.
    [InlineData("<Self where Self : Kit.P>", null, -1, null)]
    public void OwnGenericRequirementsAreRebuiltFromTheAbiSignature(string genericSig, string sugaredSig, int enclosingDepth, string expected)
        => Assert.Equal(expected, SwiftABIParser.ComputeOwnGenericRequirements(genericSig, sugaredSig, enclosingDepth));

    [Fact]
    public void AMemberWithoutOverloadsStillReadsItsLabelOnlyEntry()
    {
        var result = Parse(SwiftInterfaceFacts.Empty with
        {
            ParameterNames = new Dictionary<string, List<string>> { ["Worker.work(_:)"] = new() { "value" } },
            DefaultParameterValues = new Dictionary<string, List<string>> { ["Worker.work(_:)"] = new() { "1" } },
        }, hasDefaultArg: true);

        Assert.All(result.ModuleDecl.Types.Single().Methods.Where(m => m.Name == "work"), method =>
        {
            Assert.Equal("value", method.CSSignature[1].PrivateName);
            Assert.Equal("1", method.CSSignature[1].SwiftDefaultExpression);
        });
    }

    [Fact]
    public void ParameterNames_FreeFunctionRefinementsNeverReachAMemberThatSharesTheLabels()
    {
        // Free functions `work(_ globalInt: Int32)` / `work(_ globalText: String)` share the member's
        // labels, so the producer refines their module-level key. The member has its own type-scoped
        // entry, which it keeps.
        var result = Parse(SwiftInterfaceFacts.Empty with
        {
            ParameterNames = new Dictionary<string, List<string>>
            {
                ["Worker.work(_:)"] = new() { "member" },
                ["work(_:)"] = new() { "globalText" },
                [Refined("work(_:)", "Swift.Int32")] = new() { "globalInt" },
                [Refined("work(_:)", "Swift.String")] = new() { "globalText" },
            },
        });

        Assert.Equal("member", Overload(result, "Swift.Int32").CSSignature[1].PrivateName);
        Assert.Equal("member", Overload(result, "Swift.String").CSSignature[1].PrivateName);
    }

    [Fact]
    public void ParameterNames_AFreeFunctionNeverReadsTheKeyOfATypeNamedAfterItsModule()
    {
        // Module `TestModule` declares a type `TestModule` with `work(_ member: Int32)`, whose entry is
        // keyed `TestModule.work(_:)`, beside free functions `work(_ number: Int32)` and
        // `work(_ text: String)`. The free functions keep their own module-level entries.
        var result = Parse(SwiftInterfaceFacts.Empty with
        {
            ParameterNames = new Dictionary<string, List<string>>
            {
                ["TestModule.work(_:)"] = new() { "member" },
                ["work(_:)"] = new() { "text" },
                [Refined("work(_:)", "Swift.Int32")] = new() { "number" },
                [Refined("work(_:)", "Swift.String")] = new() { "text" },
            },
        }, freeFunctions: true);

        Assert.Equal("number", FreeFunction(result, "Swift.Int32").CSSignature[1].PrivateName);
        Assert.Equal("text", FreeFunction(result, "Swift.String").CSSignature[1].PrivateName);
    }

    [SkippableFact]
    public void Producer_KeysAnAliasSpelledOverloadUnderTheTypeTheAliasNames()
    {
        // The ABI descriptor of a module compiled from source prints `Kit.Payload` for a parameter
        // the interface spells `Kit.Outer.Item`; a dump prints it as written. The overload's facts
        // are recorded under both signatures, so either dialect finds the overload's own.
        var binaryPath = SwiftSyntaxInterfaceFactsProducer.TryLocateBinary();
        Skip.IfNot(binaryPath is not null && File.Exists(binaryPath),
            "SwiftInterfaceParser binary not found. Run `nuke compile` (or set SWIFT_INTERFACE_PARSER_PATH) and re-run tests.");
        var source = """
            // swift-module-flags: -target arm64-apple-ios15.0 -module-name Kit
            public struct Payload {
            }
            public struct Outer {
              public typealias Item = Kit.Payload
              public typealias Items = [Kit.Outer.Item]
            }
            public typealias Count = Swift.Int
            public class Box {
              public func set(_ image: Kit.Outer.Item, animated: Swift.Bool = true)
              public func set(_ index: Kit.Count, animated: Swift.Bool = false)
              public func set(_ all: Kit.Outer.Items, animated: Swift.Bool)
              public func set(_ text: Swift.String, animated: Swift.Bool)
            }
            """;
        var path = Path.Combine(Path.GetTempPath(), $"OverloadAliasFacts-{Guid.NewGuid()}.swiftinterface");
        File.WriteAllText(path, source);
        try
        {
            var facts = new SwiftSyntaxInterfaceFactsProducer(binaryPath!).Produce(path, NullLogger.Instance).Facts;

            string Names(string signature) => string.Join(",", facts.ParameterNames![$"Box.set(_:animated:)|{signature}"]);
            Assert.Equal("image,animated", Names(MemberSignatureNormalizer.BuildSignature(new[] { "Kit.Payload", "Swift.Bool" })));
            Assert.Equal("image,animated", Names(MemberSignatureNormalizer.BuildSignature(new[] { "Kit.Outer.Item", "Swift.Bool" })));
            Assert.Equal("index,animated", Names(MemberSignatureNormalizer.BuildSignature(new[] { "Swift.Int", "Swift.Bool" })));
            Assert.Equal("all,animated", Names(MemberSignatureNormalizer.BuildSignature(new[] { "[Kit.Payload]", "Swift.Bool" })));
            Assert.Equal("text,animated", Names(MemberSignatureNormalizer.BuildSignature(new[] { "Swift.String", "Swift.Bool" })));
            Assert.Equal("true", facts.DefaultParameterValues![
                $"Box.set(_:animated:)|{MemberSignatureNormalizer.BuildSignature(new[] { "Kit.Payload", "Swift.Bool" })}"][1]);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [SkippableFact]
    public void Producer_KeysOverloadsSpelledThroughAGenericOrExtensionAliasUnderTheTypesTheyName()
    {
        // A generic alias is keyed with its arguments in place of its parameters, and an alias
        // declared in an extension under the extended type the extension spells.
        var source = """
            // swift-module-flags: -target arm64-apple-ios15.0 -module-name Kit
            public struct Payload {
            }
            public struct Host {
            }
            extension Kit.Host {
              public typealias Alias = Kit.Payload
            }
            public typealias Items<T> = [T]
            public class Box {
              public func h(_ values: Kit.Items<Swift.Int32>, n: Swift.Int32 = 3)
              public func h(_ count: Swift.Int32, n: Swift.Int32 = 4)
              public func k(_ aliased: Kit.Host.Alias, n: Swift.Int32 = 5)
              public func k(_ count: Swift.Int32, n: Swift.Int32 = 6)
            }
            """;
        var facts = ProduceFacts(source);

        string Names(string key, params string[] types)
            => string.Join(",", facts.ParameterNames![MemberSignatureNormalizer.ComposeKey(key, MemberSignatureNormalizer.BuildSignature(types))]);
        Assert.Equal("values,n", Names("Box.h(_:n:)", "[Swift.Int32]", "Swift.Int32"));
        Assert.Equal("count,n", Names("Box.h(_:n:)", "Swift.Int32", "Swift.Int32"));
        Assert.Equal("aliased,n", Names("Box.k(_:n:)", "Kit.Payload", "Swift.Int32"));
        Assert.Equal("count,n", Names("Box.k(_:n:)", "Swift.Int32", "Swift.Int32"));
    }

    [SkippableFact]
    public void Producer_KeysAFunctionTypeAliasUnderAnOptionalInItsParentheses()
    {
        // An alias of a function type under `?` keeps its parentheses, whether the function type
        // is the alias's target or a generic alias's argument: `(() -> Int32)?`, not `() -> Int32?`.
        var source = """
            // swift-module-flags: -target arm64-apple-ios15.0 -module-name Kit
            public typealias Callback = () -> Swift.Int32
            public typealias Maybe<T> = T?
            public class Box {
              public func p(_ callback: Kit.Callback?, n: Swift.Int32 = 1)
              public func p(_ count: Swift.Int32, n: Swift.Int32 = 2)
              public func q(_ callback: Kit.Maybe<() -> Swift.Int32>, n: Swift.Int32 = 3)
              public func q(_ count: Swift.Int32, n: Swift.Int32 = 4)
            }
            """;
        var facts = ProduceFacts(source);

        Assert.Equal("callback,n", Names(facts, "Box.p(_:n:)", "(() -> Swift.Int32)?", "Swift.Int32"));
        Assert.Equal("callback,n", Names(facts, "Box.q(_:n:)", "(() -> Swift.Int32)?", "Swift.Int32"));
    }

    [SkippableFact]
    public void Producer_KeysAnAliasUnderAGenericOwnerWithTheOwnersArgumentsInPlace()
    {
        // A generic owner's arguments bind the owner's parameters in the alias's target.
        var source = """
            // swift-module-flags: -target arm64-apple-ios15.0 -module-name Kit
            public struct Host<T> {
              public typealias Values<U> = [U]
              public typealias Pairs<U> = [(T, U)]
            }
            public class Box {
              public func r(_ values: Kit.Host<Swift.Int32>.Values<Swift.Int32>, n: Swift.Int32 = 5)
              public func r(_ pairs: Kit.Host<Swift.Int32>.Pairs<Swift.Bool>, n: Swift.Int32 = 6)
            }
            """;
        var facts = ProduceFacts(source);

        Assert.Equal("values,n", Names(facts, "Box.r(_:n:)", "[Swift.Int32]", "Swift.Int32"));
        Assert.Equal("pairs,n", Names(facts, "Box.r(_:n:)", "[(Swift.Int32, Swift.Bool)]", "Swift.Int32"));
    }

    [SkippableFact]
    public void Producer_KeysOverloadsThatShareTheirWrittenSignatureByTheirDesugaredOnes()
    {
        // `s`: the two written spellings normalize alike, but one alias names an array and the
        // other a scalar. `t`: an alias declared in an extension of a generic type substitutes its
        // own argument, which is all its target uses.
        var source = """
            // swift-module-flags: -target arm64-apple-ios15.0 -module-name Kit
            public struct Host<T> {
              public typealias A<U> = [U]
              public typealias B<U> = U
            }
            public struct ExtHost<T> {}
            extension Kit.ExtHost {
              public typealias Values<U> = [U]
            }
            public class Box {
              public func s(_ list: Kit.Host<Swift.Int32>.A<Swift.Int32>, n: Swift.Int32 = 7)
              public func s(_ scalar: Kit.Host<Swift.Int32>.B<Swift.Int32>, n: Swift.Int32 = 8)
              public func t(_ values: Kit.ExtHost<Swift.Int32>.Values<Swift.Int32>, n: Swift.Int32 = 9)
              public func t(_ text: Swift.String, n: Swift.Int32 = 10)
            }
            """;
        var facts = ProduceFacts(source);

        Assert.Equal("list,n", Names(facts, "Box.s(_:n:)", "[Swift.Int32]", "Swift.Int32"));
        Assert.Equal("scalar,n", Names(facts, "Box.s(_:n:)", "Swift.Int32", "Swift.Int32"));
        Assert.Equal("values,n", Names(facts, "Box.t(_:n:)", "[Swift.Int32]", "Swift.Int32"));
    }

    private static string Names(PartialSwiftInterfaceFacts facts, string key, params string[] types)
        => string.Join(",", facts.ParameterNames![MemberSignatureNormalizer.ComposeKey(key, MemberSignatureNormalizer.BuildSignature(types))]);

    [SkippableFact]
    public void Producer_MarksAFamilyWhoseOverloadsShareASignatureAmbiguous()
    {
        // `f`: each alias names a type whose last name is the other alias's, so the written key of
        // one overload is the desugared key of the other, and nothing else tells them apart: the
        // producer marks the family. `g`: two overloads differ only in a where clause, which keys
        // each of them, so the family is not marked; neither is `h`, which its types separate.
        var source = """
            // swift-module-flags: -target arm64-apple-ios15.0 -module-name Kit
            public enum Left { public struct B {} }
            public enum Right { public struct A {} }
            public typealias A = Kit.Left.B
            public typealias B = Kit.Right.A
            public class Box {
              public func f(_ left: Kit.A, n: Swift.Int32 = 1)
              public func f(_ right: Kit.B, n: Swift.Int32 = 2)
              public func g<T>(_ first: T, n: Swift.Int32 = 1) where T : Swift.Equatable
              public func g<T>(_ second: T, n: Swift.Int32 = 2) where T : Swift.Hashable
              public func h(_ text: Swift.String, n: Swift.Int32 = 1)
              public func h(_ count: Swift.Int32, n: Swift.Int32 = 2)
            }
            """;
        var facts = ProduceFacts(source);

        string Marker(string key) => MemberSignatureNormalizer.ComposeKey(key, MemberSignatureNormalizer.AmbiguousFamilySignature);
        Assert.True(facts.ParameterNames!.ContainsKey(Marker("Box.f(_:n:)")));
        Assert.True(facts.DefaultParameterValues!.ContainsKey(Marker("Box.f(_:n:)")));
        Assert.False(facts.ParameterNames!.ContainsKey(Marker("Box.g(_:n:)")));
        Assert.False(facts.ParameterNames!.ContainsKey(Marker("Box.h(_:n:)")));
    }

    [SkippableFact]
    public void Producer_MarksAnAmbiguousFamilyWithTheNamesEveryOverloadAgreesOn()
    {
        // Each alias names a type whose last name is the other alias's, so the two overloads share
        // both of their signatures and declare no generic requirement that could tell them apart.
        // They agree on `n` and differ on the first name.
        var source = """
            // swift-module-flags: -target arm64-apple-ios15.0 -module-name Kit
            public enum Left { public struct B {} }
            public enum Right { public struct A {} }
            public typealias A = Kit.Left.B
            public typealias B = Kit.Right.A
            public class Box {
              public func f(_ left: Kit.A, n: Swift.Int32)
              public func f(_ right: Kit.B, n: Swift.Int32)
            }
            """;
        var facts = ProduceFacts(source);

        var marker = MemberSignatureNormalizer.ComposeKey("Box.f(_:n:)", MemberSignatureNormalizer.AmbiguousFamilySignature);
        Assert.Equal(new[] { "", "n" }, facts.ParameterNames![marker]);
    }

    [SkippableFact]
    public void Producer_KeysOverloadsThatDifferOnlyInTheirGenericRequirementsByThoseRequirements()
    {
        // Overloads with the same labels and the same parameter types, told apart only by their
        // generic parameter's constraint (a where clause or an inline constraint). Each keeps its own
        // parameter names and defaults under `signature@where:requirements`, and the key the ABI side
        // rebuilds from the declaration's generic signature finds it. A requirement on the enclosing
        // type's parameter is the type's, not the overload's, so both sides leave it out of the key.
        var source = """
            // swift-module-flags: -target arm64-apple-ios15.0 -module-name Kit
            import Foundation
            public protocol Digest {}
            public struct Sig {}
            public struct Signer {
              public func signature<D>(for data: D) throws -> Kit.Sig where D : Foundation.DataProtocol
              public func signature<D>(for digest: D) throws -> Kit.Sig where D : Kit.Digest
              public func check<D>(_ sig: Kit.Sig, for data: D, strict: Swift.Bool = true) -> Swift.Bool where D : Foundation.DataProtocol
              public func check<D: Kit.Digest>(_ sig: Kit.Sig, for digest: D, strict: Swift.Bool = false) -> Swift.Bool
              public func mixed<D>(_ bytes: D) where D : Swift.Collection, D.Element == Swift.UInt8
              public func mixed<D>(_ tagged: D) where D : Kit.Digest & Swift.Sendable
            }
            public struct Box<T> {
              public func put<D>(_ plain: D) where D : Kit.Digest
              public func put<D>(_ equatable: D) where D : Kit.Digest, T : Swift.Equatable, D : Swift.Hashable
            }
            """;
        var facts = ProduceFacts(source);

        string Key(string bareKey, string[] parameterTypes, string genericSig, string sugaredSig, int enclosingDepth)
        {
            var requirements = SwiftABIParser.ComputeOwnGenericRequirements(genericSig, sugaredSig, enclosingDepth);
            Assert.NotNull(requirements);
            return MemberSignatureNormalizer.ComposeKey(bareKey, MemberSignatureNormalizer.WithRequirements(
                MemberSignatureNormalizer.BuildSignature(parameterTypes), requirements!));
        }

        var dataSignature = Key("Signer.signature(for:)", new[] { "D" },
            "<τ_0_0 where τ_0_0 : Foundation.DataProtocol>", "<D where D : Foundation.DataProtocol>", -1);
        var digestSignature = Key("Signer.signature(for:)", new[] { "D" },
            "<τ_0_0 where τ_0_0 : Kit.Digest>", "<D where D : Kit.Digest>", -1);
        Assert.Equal(new[] { "data" }, facts.ParameterNames![dataSignature]);
        Assert.Equal(new[] { "digest" }, facts.ParameterNames![digestSignature]);

        var dataCheck = Key("Signer.check(_:for:strict:)", new[] { "Kit.Sig", "D", "Swift.Bool" },
            "<τ_0_0 where τ_0_0 : Foundation.DataProtocol>", "<D where D : Foundation.DataProtocol>", -1);
        var digestCheck = Key("Signer.check(_:for:strict:)", new[] { "Kit.Sig", "D", "Swift.Bool" },
            "<τ_0_0 where τ_0_0 : Kit.Digest>", "<D where D : Kit.Digest>", -1);
        Assert.Equal(new[] { "sig", "data", "strict" }, facts.ParameterNames![dataCheck]);
        Assert.Equal(new[] { "sig", "digest", "strict" }, facts.ParameterNames![digestCheck]);
        Assert.Equal("true", facts.DefaultParameterValues![dataCheck][2]);
        Assert.Equal("false", facts.DefaultParameterValues![digestCheck][2]);

        // The ABI lists each constraint of a composition as its own requirement, and a same-type
        // requirement on an associated type with the subject's path.
        Assert.Equal(new[] { "bytes" }, facts.ParameterNames![Key("Signer.mixed(_:)", new[] { "D" },
            "<τ_0_0 where τ_0_0 : Swift.Collection, τ_0_0.Element == Swift.UInt8>",
            "<D where D : Swift.Collection, D.Element == Swift.UInt8>", -1)]);
        Assert.Equal(new[] { "tagged" }, facts.ParameterNames![Key("Signer.mixed(_:)", new[] { "D" },
            "<τ_0_0 where τ_0_0 : Kit.Digest, τ_0_0 : Swift.Sendable>",
            "<D where D : Kit.Digest, D : Swift.Sendable>", -1)]);

        // A generic method of a generic type: its own parameter sits one depth below the type's.
        Assert.Equal(new[] { "plain" }, facts.ParameterNames![Key("Box.put(_:)", new[] { "D" },
            "<τ_0_0, τ_1_0 where τ_1_0 : Kit.Digest>", "<T, D where D : Kit.Digest>", 0)]);
        Assert.Equal(new[] { "equatable" }, facts.ParameterNames![Key("Box.put(_:)", new[] { "D" },
            "<τ_0_0, τ_1_0 where τ_0_0 : Swift.Equatable, τ_1_0 : Kit.Digest, τ_1_0 : Swift.Hashable>",
            "<T, D where T : Swift.Equatable, D : Kit.Digest, D : Swift.Hashable>", 0)]);

        string Marker(string key) => MemberSignatureNormalizer.ComposeKey(key, MemberSignatureNormalizer.AmbiguousFamilySignature);
        Assert.False(facts.ParameterNames!.ContainsKey(Marker("Signer.signature(for:)")));
        Assert.False(facts.ParameterNames!.ContainsKey(Marker("Signer.check(_:for:strict:)")));
    }

    private static PartialSwiftInterfaceFacts ProduceFacts(string source)
    {
        var binaryPath = SwiftSyntaxInterfaceFactsProducer.TryLocateBinary();
        Skip.IfNot(binaryPath is not null && File.Exists(binaryPath),
            "SwiftInterfaceParser binary not found. Run `nuke compile` (or set SWIFT_INTERFACE_PARSER_PATH) and re-run tests.");
        var path = Path.Combine(Path.GetTempPath(), $"OverloadFacts-{Guid.NewGuid()}.swiftinterface");
        File.WriteAllText(path, source);
        try
        {
            return new SwiftSyntaxInterfaceFactsProducer(binaryPath!).Produce(path, NullLogger.Instance).Facts;
        }
        finally
        {
            File.Delete(path);
        }
    }

    [SkippableFact]
    public void Producer_RefinesFactsOfOverloadsThatShareTheirLabels()
    {
        var binaryPath = SwiftSyntaxInterfaceFactsProducer.TryLocateBinary();
        Skip.IfNot(binaryPath is not null && File.Exists(binaryPath),
            "SwiftInterfaceParser binary not found. Run `nuke compile` (or set SWIFT_INTERFACE_PARSER_PATH) and re-run tests.");
        var source = """
            // swift-module-flags: -module-name Kit
            public protocol Shape {
            }
            public class Box {
              public func f(_ a: Swift.Int, _ s: any Kit.Shape) -> Swift.Int
              public func f(_ b: Swift.Int, _ c: @escaping () -> Swift.Int) -> Swift.Int
              public func h(value: Swift.Int = 7) -> Swift.Int
              public func h(value: Swift.String) -> Swift.String
              public func only(_ x: Swift.Int)
            }
            """;
        var path = Path.Combine(Path.GetTempPath(), $"OverloadFacts-{Guid.NewGuid()}.swiftinterface");
        File.WriteAllText(path, source);
        try
        {
            var facts = new SwiftSyntaxInterfaceFactsProducer(binaryPath!).Produce(path, NullLogger.Instance).Facts;

            var names = facts.ParameterNames!
                .Where(e => e.Key.StartsWith("Box.f(_:_:)|", StringComparison.Ordinal))
                .Select(e => string.Join(",", e.Value))
                .OrderBy(v => v, StringComparer.Ordinal)
                .ToArray();
            Assert.Equal(new[] { "a,s", "b,c" }, names);

            var defaults = facts.DefaultParameterValues!
                .Where(e => e.Key.StartsWith("Box.h(value:)|", StringComparison.Ordinal))
                .Select(e => e.Value.Single() ?? "<none>")
                .OrderBy(v => v, StringComparer.Ordinal)
                .ToArray();
            Assert.Equal(new[] { "7", "<none>" }, defaults);

            // A member with no label-sharing sibling gains no refinement; the label-only entries stay.
            Assert.DoesNotContain(facts.ParameterNames!.Keys, k => k.StartsWith("Box.only(_:)|", StringComparison.Ordinal));
            Assert.True(facts.ParameterNames!.ContainsKey("Box.f(_:_:)"));
            Assert.True(facts.ParameterNames!.ContainsKey("Box.only(_:)"));
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static string Refined(string key, string swiftParameterType)
        => MemberSignatureNormalizer.ComposeKey(key, MemberSignatureNormalizer.BuildSignature(new[] { swiftParameterType }));

    private static MethodDecl Overload(ModuleParsingResult result, string parameterType)
        => result.ModuleDecl.Types.Single().Methods.Single(m => m.Name == "work" && m.CSSignature[1].SwiftTypeSpec.ToString() == parameterType);

    private static MethodDecl FreeFunction(ModuleParsingResult result, string parameterType)
        => result.ModuleDecl.Methods.Single(m => m.Name == "work" && m.CSSignature[1].SwiftTypeSpec.ToString() == parameterType);

    private static ModuleParsingResult Parse(SwiftInterfaceFacts facts, bool hasDefaultArg = false, bool freeFunctions = false)
    {
        const string prefix = "$s10TestModule6WorkerV";
        var worker = Node("TypeDecl", "Worker", prefix, "Struct");
        worker.Children = new[] { "Int32", "String", "Bool" }.Select(p => Function(prefix, p, hasDefaultArg)).ToArray();
        var children = new List<Node> { Node("Import", "TestModule", "$s"), worker };
        if (freeFunctions)
            children.AddRange(new[] { "Int32", "String" }.Select(p => Function("$s10TestModule", p, hasDefaultArg)));
        var root = new ABIRootNode
        {
            ABIRoot = new RootNode
            {
                Kind = "Root", Name = "Root", PrintedName = "Root",
                Children = children.ToArray()
            }
        };
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, JsonConvert.SerializeObject(root));
            var constructor = typeof(DemanglingResults).GetConstructor(BindingFlags.NonPublic | BindingFlags.Instance,
                binder: null, new[] { typeof(IReduction[]), typeof(HashSet<string>) }, modifiers: null);
            var demangling = (DemanglingResults)constructor.Invoke(new object[] { Array.Empty<IReduction>(), new HashSet<string>() });
            return new SwiftABIParser(path, new TypeDatabase(), demangling, NullLogger<SwiftABIParser>.Instance, facts).ParseModule();
        }
        finally { File.Delete(path); }
    }

    private static Node Function(string parentMangle, string parameter, bool hasDefaultArg)
    {
        var parameterMangle = parameter switch { "Int32" => "s5Int32V", "String" => "SS", _ => "Sb" };
        var method = Node("Function", "work", parentMangle + "4workyys5Int32V" + parameterMangle + "F", "Func");
        method.PrintedName = "work(_:)";
        var argument = Nominal(parameter);
        argument.hasDefaultArg = hasDefaultArg;
        method.Children = new[] { Nominal("Int32"), argument };
        return method;
    }

    private static Node Nominal(string name)
    {
        var node = Node("TypeNominal", name, "$s", module: "Swift");
        node.PrintedName = "Swift." + name;
        return node;
    }

    private static Node Node(string kind, string name, string mangled, string declKind = "", string module = "TestModule") => new()
    {
        Kind = kind, DeclKind = declKind, Name = name, PrintedName = name, MangledName = mangled,
        ModuleName = module, DeclAttributes = new[] { "AccessControl" }, @static = false,
        IsInternal = false, GenericSig = null, sugared_genericSig = null, throwing = false,
        AccessorKind = null, EnumRawTypeName = null, paramValueOwnership = null, hasDefaultArg = null,
        Children = Array.Empty<Node>(), Conformances = Array.Empty<Node>(), Accessors = Array.Empty<Node>()
    };
}
