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
