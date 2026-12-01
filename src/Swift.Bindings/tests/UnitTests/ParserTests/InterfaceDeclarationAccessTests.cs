// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using System;
using System.IO;
using BindingsGeneration.Producers;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// Whether the SwiftInterfaceParser host reads a declaration as public depends on its own
/// access level, never on the other modifiers an interface prints with it, and a keyword-named
/// member keys by its unescaped name. <c>PublicMemberNames</c> is negative space for the ABI
/// parser: a public member missing from it is withdrawn as module-internal, so every spelling
/// below once cost a consumer a working member (<c>public __consuming func makeIterator()</c>
/// on a Sequence conformer, <c>public func `repeat`(count:)</c>).
/// </summary>
public class InterfaceDeclarationAccessTests(InterfaceDeclarationAccessTests.PublicDeclarations declarations)
    : IClassFixture<InterfaceDeclarationAccessTests.PublicDeclarations>
{
    [SkippableTheory]
    // Ownership modifiers, old and new spellings.
    [InlineData("Box.makeIterator()", "public __consuming func makeIterator() -> Kit.Box.Iterator")]
    [InlineData("Box.take()", "public consuming func take() -> Swift.Int")]
    [InlineData("Box.peek()", "public borrowing func peek() -> Swift.Int")]
    [InlineData("Box.bump()", "public mutating func bump()")]
    [InlineData("Box.touch()", "public nonmutating func touch()")]
    // Isolation, dispatch and storage modifiers after the access keyword.
    [InlineData("Box.detached()", "public nonisolated func detached()")]
    [InlineData("Box.observed()", "public dynamic func observed()")]
    [InlineData("Box.refresh()", "public final override func refresh()")]
    [InlineData("Box.make()", "public static func make() -> Kit.Box")]
    [InlineData("Box.init(value:)", "public nonisolated init(value: Swift.Int)")]
    [InlineData("Box.observedValue", "public dynamic var observedValue: Swift.Int { get }")]
    [InlineData("Box.owner", "public unowned(unsafe) var owner: Swift.AnyObject")]
    [InlineData("Box.label", "public nonisolated var label: Swift.String { get }")]
    [InlineData("Box.count", "public private(set) var count: Swift.Int { get }")]
    [InlineData("Box.subscript(_:)", "public final subscript(key: Swift.String) -> Swift.Int { get }")]
    [InlineData("Box.subscript(index:)", "public nonmutating subscript(index index: Swift.Int) -> Swift.Int { get nonmutating set }")]
    // Keyword-named members print backticked.
    [InlineData("Box.repeat(count:)", "public func `repeat`(count: Swift.Int) -> Kit.Box")]
    [InlineData("Box.default()", "public static func `default`() -> Kit.Box")]
    [InlineData("Box.class", "public var `class`: Swift.Int { get }")]
    public void PublicMember_IsPublicWhateverModifiersFollowTheAccessKeyword(string expectedKey, string declaration)
    {
        Assert.True(declarations.Facts.PublicMemberNames!.Contains(expectedKey),
            $"Expected '{declaration}' to appear as '{expectedKey}' in the public member names.");
    }

    [SkippableFact]
    public void OpenClassMembers_ArePublicWithOverrideAndClassModifiers()
    {
        var facts = declarations.Facts;
        Assert.Contains("Node.refresh()", facts.PublicMemberNames!);
        Assert.Contains("Node.make()", facts.PublicMemberNames!);
        Assert.Contains("Node.subscript(_:)", facts.PublicMemberNames!);
        Assert.Contains("Node.init(seed:)", facts.PublicMemberNames!);
    }

    [SkippableFact]
    public void TypeWithExtraModifiers_ScopesItsMembers()
    {
        // `public indirect enum` used to fail the type-scope shape, so the type was missing from
        // the public type names and its members were keyed bare: both read as internal.
        var facts = declarations.Facts;
        Assert.Contains("Tree", facts.PublicTypeNames!);
        Assert.Contains("Tree.depth(limit:)", facts.PublicMemberNames!);
        Assert.DoesNotContain("depth(limit:)", facts.PublicMemberNames!);
        Assert.Equal("limit", Assert.Single(facts.ParameterNames!["Tree.depth(limit:)"]));
        Assert.Equal("8", facts.DefaultParameterValues!["Tree.depth(limit:)"][0]);
        Assert.True(facts.AvailabilityAnnotations!.ContainsKey("Tree"));
        Assert.True(facts.AvailabilityAnnotations!.ContainsKey("Tree.depth(limit:)"));
    }

    [SkippableFact]
    public void NonPublicMembers_StayOutOfThePublicSet()
    {
        var facts = Produce("""
            // swift-module-flags: -module-name Kit
            public struct Box {
              @usableFromInline
              internal func hidden()
              @usableFromInline
              internal var storage: Swift.Int
              public internal(set) var visible: Swift.Int { get }
              @usableFromInline
              package func packaged()
              @inlinable internal func inlined() -> Swift.Int {
                    1
                }
            }
            """);
        Assert.DoesNotContain("Box.hidden()", facts.PublicMemberNames!);
        Assert.DoesNotContain("Box.storage", facts.PublicMemberNames!);
        Assert.DoesNotContain("Box.packaged()", facts.PublicMemberNames!);
        Assert.DoesNotContain("Box.inlined()", facts.PublicMemberNames!);
        Assert.Contains("Box.visible", facts.PublicMemberNames!);
        // The internal set lists what the ABI cannot tell apart from public: an @inlinable
        // internal member. A @usableFromInline member's ABI node names that attribute itself.
        Assert.Contains("Box.inlined()", facts.InternalMemberKeys!);
        Assert.DoesNotContain("Box.hidden()", facts.InternalMemberKeys!);
        Assert.DoesNotContain("Box.storage", facts.InternalMemberKeys!);
    }

    [SkippableFact]
    public void MemberKeys_ExtensionOfANestedTypeSpelledWithoutItsModule_KeepsTheOuterType()
    {
        // An interface printed with types as written can extend `Outer.Inner` with no module
        // component; only a leading component naming a module (this one or an import) is dropped.
        var facts = Produce("""
            // swift-module-flags: -module-name Kit
            import Base
            public struct Outer {
              public struct Inner {
              }
            }
            extension Outer.Inner {
              public func probe()
              @inlinable internal func check() -> Swift.Bool {
                    true
                }
            }
            extension Kit.Outer {
              public func viaModule()
            }
            extension Base.Anchor {
              public struct Hosted {
                public init(value: Swift.Int)
              }
            }
            """);
        Assert.Contains("Outer.Inner.probe()", facts.PublicMemberNames!);
        Assert.Contains("Anchor.Hosted.init(value:)", facts.PublicMemberNames!);
        Assert.Contains("Outer.Inner.check()", facts.InternalMemberKeys!);
        Assert.Contains("Outer.viaModule()", facts.PublicMemberNames!);
        Assert.DoesNotContain("Inner.probe()", facts.PublicMemberNames!);
    }

    [SkippableFact]
    public void MemberKeys_CarryTheOwnersFullNestingPath()
    {
        // Keyed by the innermost name, two sibling SealedBox types shared every key, and one
        // type's internal init withdrew the other's public one.
        var facts = Produce("""
            // swift-module-flags: -module-name Kit
            public enum Sealer {
            }
            public enum Cipher {
            }
            extension Kit.Sealer {
              @frozen public struct SealedBox {
                public let combined: [Swift.UInt8]
                @inlinable public init<D>(combined: D) throws where D : Swift.Collection, D.Element == Swift.UInt8 {
                        self.combined = Array(combined)
                    }
              }
            }
            extension Kit.Cipher {
              public enum Mode {
                public struct SealedBox {
                  @usableFromInline
                  internal init(combined: [Swift.UInt8])
                  @inlinable internal func check() -> Swift.Bool {
                        true
                    }
                  public subscript(index: Swift.Int) -> Swift.UInt8 { get }
                }
              }
            }
            public struct Outer {
              public struct Inner {
                public func helper()
              }
            }
            public func tlMain()
            """);
        Assert.Contains("Sealer.SealedBox.init(combined:)", facts.PublicMemberNames!);
        Assert.Contains("Sealer.SealedBox.combined", facts.PublicMemberNames!);
        Assert.Contains("Cipher.Mode.SealedBox.subscript(_:)", facts.PublicMemberNames!);
        Assert.Contains("Cipher.Mode.SealedBox.check()", facts.InternalMemberKeys!);
        Assert.Contains("Outer.Inner.helper()", facts.PublicMemberNames!);
        Assert.Contains("tlMain()", facts.PublicMemberNames!);
        Assert.DoesNotContain(facts.PublicMemberNames!, k => k.StartsWith("SealedBox.", StringComparison.Ordinal));
        Assert.DoesNotContain(facts.InternalMemberKeys!, k => k.StartsWith("SealedBox.", StringComparison.Ordinal));
        Assert.DoesNotContain("Inner.helper()", facts.PublicMemberNames!);
        Assert.DoesNotContain("Cipher.Mode.SealedBox.init(combined:)", facts.InternalMemberKeys!);
    }

    [SkippableFact]
    public void SignatureFacts_FollowTheAccessLevelAndUnescapedName()
    {
        // Defaults were read only for an allow-listed modifier shape, so an override's,
        // a required init's or a keyword-named member's defaults were lost, and with them
        // the default-trimmed overloads.
        var facts = declarations.Facts;
        Assert.Equal("1.0", facts.DefaultParameterValues!["Clip.play(rate:)"][0]);
        Assert.Equal("0", facts.DefaultParameterValues!["Clip.init(seed:)"][0]);
        Assert.Equal("2", facts.DefaultParameterValues!["Clip.repeat(count:)"][0]);
        Assert.Equal("0.5", facts.DefaultParameterValues!["Clip.detached(after:)"][0]);
        Assert.Equal("false", facts.DefaultParameterValues!["Clip.consumed(flag:)"][0]);
        Assert.Equal("count", Assert.Single(facts.ParameterNames!["Clip.repeat(count:)"]));
        Assert.Equal("delay", Assert.Single(facts.ParameterNames!["Clip.detached(after:)"]));
    }

    [SkippableFact]
    public void AvailabilityFacts_FollowTheAccessLevelAndUnescapedName()
    {
        // A member floor the walker skipped leaves the member on its type's lower floor,
        // so nothing guards a call that reaches a weak import absent on an older OS.
        var facts = Produce("""
            // swift-module-flags: -module-name Kit
            public struct Box {
              @available(iOS 18.0, macOS 15.0, *)
              public __consuming func makeIterator() -> Swift.Int
              @available(iOS 18.0, macOS 15.0, *)
              public func `repeat`(count: Swift.Int) -> Kit.Box
              @available(iOS 18.0, macOS 15.0, *)
              public nonisolated var label: Swift.String { get }
              @available(iOS 18.0, macOS 15.0, *)
              public var `class`: Swift.Int { get }
            }
            open class Node {
              @available(iOS 18.0, macOS 15.0, *)
              open override func refresh()
              @available(iOS 18.0, macOS 15.0, *)
              public required init(seed: Swift.Int)
              @available(iOS 18.0, macOS 15.0, *)
              open override subscript(index: Swift.Int) -> Swift.Int { get }
            }
            """);
        foreach (var key in new[]
                 {
                     "Box.makeIterator()", "Box.repeat(count:)", "Box.label", "Box.class",
                     "Node.refresh()", "Node.init(seed:)", "Node.subscript(_:)",
                 })
        {
            Assert.True(facts.AvailabilityAnnotations!.ContainsKey(key), $"no availability for {key}");
        }
    }

    [SkippableFact]
    public void KeywordNamedProtocol_KeysItsProtocolFactsByTheUnescapedName()
    {
        // The interface prints a keyword-named protocol backticked; the ABI JSON names it bare.
        var facts = declarations.Facts;
        Assert.Contains("default", facts.ConventionCProtocols!);
        Assert.True(facts.ConventionCProtocolPositions!.ContainsKey("default"));
        Assert.True(facts.HiddenRequirementProtocols!.ContainsKey("default"));
    }

    public sealed class PublicDeclarations
    {
        // These assertions only read the facts. Keep the separate interface for the
        // negative-space test and the availability declarations with different shapes.
        private readonly Lazy<PartialSwiftInterfaceFacts> _facts = new(() => Produce("""
            // swift-module-flags: -module-name Kit
            public struct Box {
              public struct Iterator { }
              public __consuming func makeIterator() -> Kit.Box.Iterator
              public consuming func take() -> Swift.Int
              public borrowing func peek() -> Swift.Int
              public mutating func bump()
              public nonmutating func touch()
              public nonisolated func detached()
              public dynamic func observed()
              public final override func refresh()
              public static func make() -> Kit.Box
              public nonisolated init(value: Swift.Int)
              public dynamic var observedValue: Swift.Int { get }
              public unowned(unsafe) var owner: Swift.AnyObject
              public nonisolated var label: Swift.String { get }
              public private(set) var count: Swift.Int { get }
              public final subscript(key: Swift.String) -> Swift.Int { get }
              public nonmutating subscript(index index: Swift.Int) -> Swift.Int { get nonmutating set }
              public func `repeat`(count: Swift.Int) -> Kit.Box
              public static func `default`() -> Kit.Box
              public var `class`: Swift.Int { get }
            }
            open class Node {
              open override func refresh()
              open class func make() -> Kit.Node
              open override subscript(index: Swift.Int) -> Swift.Int { get }
              public required init(seed: Swift.Int)
            }
            @available(iOS 17.0, macOS 14.0, *)
            public indirect enum Tree {
              case leaf
              case node(Kit.Tree, Kit.Tree)
              @available(iOS 18.0, macOS 15.0, *)
              public func depth(limit: Swift.Int = 8) -> Swift.Int
            }
            open class Clip {
              open override func play(rate: Swift.Double = 1.0)
              public required init(seed: Swift.Int = 0)
              public func `repeat`(count: Swift.Int = 2) -> Kit.Clip
              public nonisolated func detached(after delay: Swift.Double = 0.5)
              public __consuming func consumed(flag: Swift.Bool = false)
            }
            public protocol `default` {
              var __hidden: Swift.Int { get }
              func run(_ callback: @convention(c) () -> Swift.Void)
            }
            """));

        internal PartialSwiftInterfaceFacts Facts => _facts.Value;
    }

    private static PartialSwiftInterfaceFacts Produce(string source)
    {
        var binaryPath = SwiftSyntaxInterfaceFactsProducer.TryLocateBinary();
        Xunit.Skip.IfNot(binaryPath is not null && File.Exists(binaryPath),
            "SwiftInterfaceParser binary not found. Run `nuke compile` (or set SWIFT_INTERFACE_PARSER_PATH).");
        var path = Path.Combine(Path.GetTempPath(), $"DeclAccess-{Guid.NewGuid()}.swiftinterface");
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
}
