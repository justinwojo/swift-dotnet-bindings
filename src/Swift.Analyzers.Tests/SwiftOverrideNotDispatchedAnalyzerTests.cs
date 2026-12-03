// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Testing;
using Xunit;

namespace Swift.Analyzers.Tests;

using AnalyzerTest = Microsoft.CodeAnalysis.CSharp.Testing.CSharpAnalyzerTest<SwiftOverrideNotDispatchedAnalyzer, DefaultVerifier>;

/// <summary>
/// Tests for SB1004 (<see cref="SwiftOverrideNotDispatchedAnalyzer"/>): a consumer's override of a
/// member of a class bound from Swift compiles and runs for C# callers, but Swift's own calls never
/// reach it. The negative cases pin what must stay quiet: the generator's own derived classes
/// (which name <c>ISwiftObject</c> again), overrides of members the bound class inherits from
/// outside Swift, and members a consumer class introduces itself.
/// </summary>
public class SwiftOverrideNotDispatchedAnalyzerTests
{
    /// <summary>
    /// Mock projection: <c>Entity</c> and <c>ModelEntity</c> stand in for bound Swift classes as the
    /// generator emits them (each names <c>ISwiftObject</c> in its own base list), and
    /// <c>ObjCBase</c> for an Objective-C base whose members a bound class overrides.
    /// </summary>
    private const string MockTypes = @"
using System;

namespace Swift.Runtime
{
    public interface ISwiftObject : IDisposable
    {
    }

    public interface ISwiftStruct : ISwiftObject
    {
    }

    [AttributeUsage(AttributeTargets.Class, Inherited = false)]
    public sealed class SwiftDispatchedOverridesAttribute : Attribute
    {
        public SwiftDispatchedOverridesAttribute(params string[] members) { }
    }

    public struct SwiftInheritanceChain { }
}

public class ObjCBase
{
    public virtual void AwakeFromNib() { }
}

public partial class Entity : ObjCBase, Swift.Runtime.ISwiftObject
{
    public virtual void DidClone(Entity source) { }
    public virtual string Name { get; set; } = """";
    public virtual event EventHandler? Changed;
    public override void AwakeFromNib() { }
    public override string ToString() { return Name; }
    public void Dispose() { }
}

public partial class ModelEntity : Entity, Swift.Runtime.ISwiftObject
{
    public override void DidClone(Entity source) { }
}

// A bound class whose generated bridge dispatches two of its members to C# overrides, and whose
// one constructor allocates the bridge.
[Swift.Runtime.SwiftDispatchedOverrides(""Host.Transform(System.Int32)"", ""Host.Adjust(System.IntPtr,System.Boolean)"", ""Host.Level"", "".ctor()"")]
public partial class Host : Swift.Runtime.ISwiftObject
{
    public virtual int Transform(int x) => x;
    public virtual int Transform(long x) => (int)x;
    public virtual long Adjust(nint by, bool flag) => by;
    public virtual int Level { get; set; }
    public virtual string Describe(string prefix) => prefix;
    public void Dispose() { }
}

// A bound subclass the generator lists nothing on: Swift reaches none of its overrides.
public partial class PlainHostChild : Host, Swift.Runtime.ISwiftObject
{
}

// A bound class with a constructor that allocates the bridge and one that does not.
[Swift.Runtime.SwiftDispatchedOverrides(""MixedHost.Transform(System.Int32)"", "".ctor(System.Int32)"")]
public partial class MixedHost : Swift.Runtime.ISwiftObject
{
    public MixedHost(int seed = 0) { }
    public MixedHost(string name) { }
    protected MixedHost(Swift.Runtime.SwiftInheritanceChain chain) { }
    public virtual int Transform(int x) => x;
    public void Dispose() { }
}

// A bound class whose Swift initializer takes an Int: the bridge-allocating constructor takes an
// nint, and the generated int convenience constructor chains to it, so both are listed.
[Swift.Runtime.SwiftDispatchedOverrides(""NativeSeedHost.Transform(System.Int32)"", "".ctor(System.IntPtr)"", "".ctor(System.Int32)"")]
public partial class NativeSeedHost : Swift.Runtime.ISwiftObject
{
    public NativeSeedHost(nint seed) { }
    public NativeSeedHost(int seed) : this((nint)seed) { }
    protected NativeSeedHost(Swift.Runtime.SwiftInheritanceChain chain) { }
    public virtual int Transform(int x) => x;
    public virtual string Describe(string prefix) => prefix;
    public void Dispose() { }
}

// A listed constructor whose argument has a default, beside an unlisted parameterless one.
[Swift.Runtime.SwiftDispatchedOverrides(""ShadowedHost.Transform(System.Int32)"", "".ctor(System.Int32)"")]
public partial class ShadowedHost : Swift.Runtime.ISwiftObject
{
    public ShadowedHost(int seed = 0) { }
    public ShadowedHost() { }
    public virtual int Transform(int x) => x;
    public void Dispose() { }
}

// A bound chain whose middle class declares a different Swift member under each C# signature of
// the root's, so the leaf's Swift override of the root's member is a C# `new` member. The middle's
// bridge carries the root's slots, not the middle's own members; the leaf's carries the leaf's.
[Swift.Runtime.SwiftDispatchedOverrides(""ShadowRoot.Tally(System.Int32)"", ""ShadowRoot.Level"", "".ctor()"")]
public partial class ShadowRoot : Swift.Runtime.ISwiftObject
{
    public virtual int Tally(int x) => x;
    public virtual int Level => 1;
    public void Dispose() { }
}

[Swift.Runtime.SwiftDispatchedOverrides(""ShadowRoot.Tally(System.Int32)"", ""ShadowRoot.Level"", "".ctor()"")]
public partial class ShadowMiddle : ShadowRoot, Swift.Runtime.ISwiftObject
{
    public new virtual string Tally(int x) => """";
    public new virtual string Level => """";
}

[Swift.Runtime.SwiftDispatchedOverrides(""ShadowLeaf.Tally(System.Int32)"", ""ShadowLeaf.Level"", "".ctor()"")]
public partial class ShadowLeaf : ShadowMiddle, Swift.Runtime.ISwiftObject
{
    public new virtual int Tally(int x) => x;
    public new virtual int Level => 3;
}

// A bound class whose bridge dispatches String and optional members, as the generator lists them:
// an optional value type with its `?`, a nullable reference type as the type itself.
[Swift.Runtime.SwiftDispatchedOverrides(""WideHost.Label(System.String)"", ""WideHost.Pick(System.Int32?)"", ""WideHost.Title"", ""WideHost.Find(WideHost)"", "".ctor(System.String)"")]
public partial class WideHost : Swift.Runtime.ISwiftObject
{
    public WideHost(string title) { }
    public virtual string Label(string text) => text;
    public virtual int? Pick(int? value) => value;
    public virtual int Pick(int value) => value;
    public virtual string? Title { get; set; }
    public virtual WideHost? Find(WideHost? other) => other;
    public virtual void Apply(Action callback) { }
    public void Dispose() { }
}

public abstract partial class Outcome : Swift.Runtime.ISwiftObject
{
    public abstract bool IsSuccess { get; }
    public void Dispose() { }
}

public partial class ValueResult : Swift.Runtime.ISwiftObject, Swift.Runtime.ISwiftStruct
{
    public virtual bool IsSuccess => false;
    public void Dispose() { }
}
";

    [Fact]
    public Task OverrideOfABoundMember_Warns() => RunAsync("""
        public class MyEntity : Entity
        {
            public override void {|#0:DidClone|}(Entity source) { }
            public override string {|#1:Name|} { get; set; } = "";
            public override event EventHandler? {|#2:Changed|};
        }
        """,
        Expect(0, "MyEntity.DidClone(Entity)", "Entity.DidClone(Entity)"),
        Expect(1, "MyEntity.Name", "Entity.Name"),
        Expect(2, "MyEntity.Changed", "Entity.Changed"));

    [Fact]
    public Task OverrideThroughABoundDerivedClass_NamesTheSwiftMemberItReplaces() => RunAsync("""
        public class MyModel : ModelEntity
        {
            public override void {|#0:DidClone|}(Entity source) { }
        }

        public class MyLeaf : MyModel
        {
            public override void {|#1:DidClone|}(Entity source) { }
        }
        """,
        Expect(0, "MyModel.DidClone(Entity)", "Entity.DidClone(Entity)"),
        Expect(1, "MyLeaf.DidClone(Entity)", "Entity.DidClone(Entity)"));

    [Fact]
    public Task BoundClassesAndMembersFromOutsideSwift_AreQuiet() => RunAsync("""
        // The generator's derived classes name ISwiftObject again; their overrides mirror Swift's.
        public partial class BoxEntity : Entity, Swift.Runtime.ISwiftObject
        {
            public override void DidClone(Entity source) { }
        }

        public class MyEntity : Entity
        {
            // Inherited from outside Swift: object and the Objective-C base.
            public override string ToString() { return "mine"; }
            public override bool Equals(object? obj) { return base.Equals(obj); }
            public override int GetHashCode() { return 0; }
            public override void AwakeFromNib() { }

            // Introduced by the consumer, so its overrides are ordinary C#.
            public virtual void Refresh() { }
        }

        public class MyLeaf : MyEntity
        {
            public override void Refresh() { }
        }

        // A hand-written projection's abstract contract has no Swift implementation to bypass.
        public sealed class SucceededOutcome : Outcome
        {
            public override bool IsSuccess => true;
        }

        // Swift never dispatches through a struct or enum projection.
        public sealed class SucceededValue : ValueResult
        {
            public override bool IsSuccess => true;
        }

        public class PlainBase
        {
            public virtual void DidClone(Entity source) { }
        }

        public class PlainDerived : PlainBase
        {
            public override void DidClone(Entity source) { }
        }
        """);

    [Fact]
    public Task OverrideSwiftReaches_IsQuiet_AndTheRestOfTheClassStillWarns() => RunAsync("""
        public class MyHost : Host
        {
            public override int Transform(int x) => 1;
            public override long Adjust(nint by, bool flag) => 2;
            public override int Level { get; set; }

            // Same name, a parameter type Swift's slot does not have.
            public override int {|#0:Transform|}(long x) => 3;
            // A member the bridge does not dispatch.
            public override string {|#1:Describe|}(string prefix) => prefix;
        }

        // The nearest bound base class decides: further consumer classes are covered too.
        public class MyLeaf : MyHost
        {
            public override int Transform(int x) => 4;
        }
        """,
        Expect(0, "MyHost.Transform(long)", "Host.Transform(long)"),
        Expect(1, "MyHost.Describe(string)", "Host.Describe(string)"));

    [Fact]
    public Task OverrideThroughABoundSubclassThatListsNothing_Warns() => RunAsync("""
        public class MyChild : PlainHostChild
        {
            public override int {|#0:Transform|}(int x) => 1;
        }
        """,
        Expect(0, "MyChild.Transform(int)", "Host.Transform(int)"));

    [Fact]
    public Task ImplicitBaseCall_ResolvesToTheParameterlessConstructor() => RunAsync("""
        // C# picks ShadowedHost(), not ShadowedHost(int seed = 0), for the implicit base() call.
        public class Implicit : ShadowedHost
        {
            public override int {|#0:Transform|}(int x) => 1;
        }

        public class Explicit : ShadowedHost
        {
            public Explicit() : base(1) { }
            public override int Transform(int x) => 2;
        }
        """,
        Expect(0, "Implicit.Transform(int)", "ShadowedHost.Transform(int)"));

    [Fact]
    public Task OverrideOnAnInstanceAConstructorBuildsWithoutTheBridge_Warns() => RunAsync("""
        public class BySeed : MixedHost
        {
            public BySeed() : base(1) { }
            public BySeed(bool flag) : this() { }
            public override int Transform(int x) => 1;
        }

        // The implicit constructor calls MixedHost(int seed = 0).
        public class ByDefault : MixedHost
        {
            public override int Transform(int x) => 2;
        }

        public class ByPrimary(int seed) : MixedHost(seed)
        {
            public override int Transform(int x) => 3;
        }

        public class ByName : MixedHost
        {
            public ByName() : base("name") { }
            public override int {|#0:Transform|}(int x) => 4;
        }

        public class ByEither : MixedHost
        {
            public ByEither() : base(2) { }
            public ByEither(string name) : base(name) { }
            public override int {|#1:Transform|}(int x) => 5;
        }

        public class ByPrimaryName(string name) : MixedHost(name)
        {
            public override int {|#2:Transform|}(int x) => 6;
        }

        // Through another C# class: every constructor of the bound class would have to allocate it.
        public class Deeper : BySeed
        {
            public override int {|#3:Transform|}(int x) => 7;
        }
        """,
        Expect(0, "ByName.Transform(int)", "MixedHost.Transform(int)"),
        Expect(1, "ByEither.Transform(int)", "MixedHost.Transform(int)"),
        Expect(2, "ByPrimaryName.Transform(int)", "MixedHost.Transform(int)"),
        Expect(3, "Deeper.Transform(int)", "MixedHost.Transform(int)"));

    [Fact]
    public Task ConstructorChainingThroughTheIntConvenienceConstructor_IsQuiet_AndAnUndispatchedOverrideStillWarns() => RunAsync("""
        // base(1) picks the generated int constructor, which chains to the bridge-allocating nint one.
        public class ByInt : NativeSeedHost
        {
            public ByInt() : base(1) { }
            public override int Transform(int x) => 1;
            public override string {|#0:Describe|}(string prefix) => prefix;
        }

        public class ByNative : NativeSeedHost
        {
            public ByNative() : base((nint)2) { }
            public override int Transform(int x) => 2;
        }

        // Through another C# class every accessible constructor counts, the int one included.
        public class Deeper : ByInt
        {
            public override int Transform(int x) => 3;
        }
        """,
        Expect(0, "ByInt.Describe(string)", "NativeSeedHost.Describe(string)"));

    [Fact]
    public Task OverrideOfAMemberHidingADispatchedOne_Warns() => RunAsync("""
        // The middle's own members share the root's C# names and parameters, but Swift reaches
        // only the root's slots through the middle's bridge.
        public class MyMiddle : ShadowMiddle
        {
            public override string {|#0:Tally|}(int x) => "";
            public override string {|#1:Level|} => "";
        }

        // The leaf's `new` members are the ones its bridge dispatches.
        public class MyShadowLeaf : ShadowLeaf
        {
            public override int Tally(int x) => 1;
            public override int Level => 2;
        }

        // The root's own members, through the root's bridge.
        public class MyShadowRoot : ShadowRoot
        {
            public override int Tally(int x) => 1;
            public override int Level => 2;
        }
        """,
        Expect(0, "MyMiddle.Tally(int)", "ShadowMiddle.Tally(int)"),
        Expect(1, "MyMiddle.Level", "ShadowMiddle.Level"));

    [Fact]
    public Task StringAndOptionalOverridesSwiftReaches_AreQuiet_AndUnsupportedShapesStillWarn() => RunAsync("""
        public class MyWide : WideHost
        {
            public MyWide() : base("t") { }
            public override string Label(string text) => text;
            public override int? Pick(int? value) => value;
            public override string? Title { get; set; }
            public override WideHost? Find(WideHost? other) => other;

            // The non-optional overload is a different slot, which the bridge does not carry.
            public override int {|#0:Pick|}(int value) => value;
            // A closure parameter stays forward-only.
            public override void {|#1:Apply|}(Action callback) { }
        }
        """,
        Expect(0, "MyWide.Pick(int)", "WideHost.Pick(int)"),
        Expect(1, "MyWide.Apply(Action)", "WideHost.Apply(Action)"));

    private static DiagnosticResult Expect(int location, string member, string swiftMember) =>
        new DiagnosticResult(SwiftOverrideNotDispatchedAnalyzer.DiagnosticId, DiagnosticSeverity.Warning)
            .WithLocation(location)
            .WithArguments(member, swiftMember);

    // Comparing the entire diagnostic set also rejects warnings on the quiet controls.
    private static Task RunAsync(string source, params DiagnosticResult[] expected)
    {
        var test = new AnalyzerTest { TestCode = MockTypes + "\n" + source };
        test.ExpectedDiagnostics.AddRange(expected);
        return test.RunAsync();
    }
}
