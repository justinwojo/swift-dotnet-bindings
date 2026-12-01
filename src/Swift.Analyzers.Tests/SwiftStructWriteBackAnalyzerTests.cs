// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Testing;
using Microsoft.CodeAnalysis.Testing;
using Xunit;

namespace Swift.Analyzers.Tests;

using AnalyzerTest = CSharpAnalyzerTest<SwiftStructWriteBackAnalyzer, DefaultVerifier>;

/// <summary>
/// Tests for SB1003 (<see cref="SwiftStructWriteBackAnalyzer"/>): mutating through a
/// Swift-struct-typed property or subscript of a Swift-backed object — by writing a member, or by
/// calling a Swift <c>mutating func</c> — changes only a temporary copy and is silently discarded.
/// The negative cases pin the shapes the analyzer must stay quiet on — a struct held in a
/// local/parameter/field, the copy-modify-write-back idiom that is the prescribed fix, a plain C#
/// owner, a <c>ref</c>-returning property (which hands back the storage, so the write lands), a call
/// whose result the caller consumes (indistinguishable from a read), and the deliberate
/// protocol-interface false negative.
/// </summary>
public class SwiftStructWriteBackAnalyzerTests
{
    /// <summary>
    /// Mock projection model: <c>ScanSettings</c>/<c>NestedSettings</c> stand in for non-frozen Swift
    /// structs (C# classes marked <c>ISwiftStruct</c>), <c>SessionSettings</c>/<c>Lens</c> for Swift
    /// classes (<c>ISwiftObject</c> only), and <c>PlainOwner</c> for consumer-authored C# that merely
    /// stores a wrapper instance.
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

public partial class ScanSettings : Swift.Runtime.ISwiftStruct
{
    public bool ReturnInputImages { get; set; }
    public int Threshold { get; set; }
    public NestedSettings Nested { get; set; }
    public int this[int index] { get { return 0; } set { } }
    public NestedSettings this[string key] { get { return Nested; } set { } }
    public void Bump(int amount) { }
    public ScanSettings Combine(int amount) { return this; }
    public string Describe() { return string.Empty; }
    public System.Threading.Tasks.Task BumpAsync(int amount)
    {
        return System.Threading.Tasks.Task.CompletedTask;
    }
    public static ScanSettings Create() { return new ScanSettings(); }
    public void Dispose() { }
}

public partial class NestedSettings : Swift.Runtime.ISwiftStruct
{
    public int Depth { get; set; }
    public void Touch() { }
    public void Dispose() { }
}

public struct FrozenRange : Swift.Runtime.ISwiftStruct
{
    public int Location { get; set; }
    public void Dispose() { }
}

public class Lens : Swift.Runtime.ISwiftObject
{
    public int Zoom { get; set; }
    public void Focus() { }
    public void Dispose() { }
}

public partial class SessionSettings : Swift.Runtime.ISwiftObject
{
    private FrozenRange _span;
    private ScanSettings _scanning = new ScanSettings();
    public ScanSettings Scanning { get; set; }
    public static ScanSettings Shared { get; set; }
    public ScanSettings Snapshot { get { return Scanning; } }
    public Lens Optics { get; set; }
    public ref FrozenRange Span { get { return ref _span; } }
    public ref ScanSettings ScanningByRef { get { return ref _scanning; } }
    public ScanSettings GetScanning() => Scanning;
    public void Dispose() { }
}

public interface IScannable
{
    ScanSettings Scanning { get; set; }
}

public class PlainOwner
{
    public ScanSettings Scanning { get; set; }
}
";

    /// <summary>
    /// The four remedy sentences SB1003 can emit. Pinned here — independently of the analyzer's
    /// own string literals — because "which advice does a consumer get" is the behaviour under
    /// test: the plain write-back recipe is actively wrong for a get-only member (it would not
    /// compile), unspellable for a subscript, and incomplete for a chain (writing back one link
    /// still mutates a copy of the link above).
    /// </summary>
    private const string WriteBackGuidance =
        "Read it into a local, mutate the local, then assign the local back: " +
        "'using var copy = ….Scanning; copy.Threshold = …; ….Scanning = copy;'.";

    private const string CallWriteBackGuidance =
        "Read it into a local, mutate the local, then assign the local back: " +
        "'using var copy = ….Scanning; copy.Bump(…); ….Scanning = copy;'.";

    private const string IndexerWriteBackGuidance =
        "Read it into a local, mutate the local, then assign the local back: " +
        "'using var copy = ….Scanning; copy[…] = …; ….Scanning = copy;'.";

    private const string NoSetterGuidance =
        "It has no setter, so there is no way to write the modified copy back; the owner cannot " +
        "be updated through it at all.";

    private const string SubscriptReceiverGuidance =
        "The element it hands back is a copy, and so is the value the subscript was read from: " +
        "assign the mutated element back through the same subscript, then assign that value back " +
        "to its own owner.";

    private const string ChainedGuidance =
        "It is itself read from a copying struct member, so every link in the chain copies: read " +
        "each link into its own local, mutate the innermost one, then assign the locals back " +
        "outward one level at a time — and if any outer link has no setter, the write cannot " +
        "reach the owner at all.";

    [Fact]
    public Task AssignmentThroughAProperty_LosesTheWrite() => RunAsync("""
        public partial class SessionSettings
        {
            public void ImplicitThisStructProperty()
            {
                {|#3:Scanning.Threshold = 5|};
            }
        }

        public class TestCases
        {
            public void MemberAssignedThroughStructProperty(SessionSettings owner)
            {
                {|#0:owner.Scanning.ReturnInputImages = true|};
            }

            public void MemberAssignedThroughStaticStructProperty()
            {
                {|#1:SessionSettings.Shared.Threshold = 3|};
            }

            public void CompoundAssignmentThroughStructProperty(SessionSettings owner)
            {
                {|#2:owner.Scanning.Threshold += 1|};
            }
        }
        """, 4);

    [Fact]
    public Task NestedAndWrappedReceivers_StillLoseTheWrite() => RunAsync("""
        #nullable enable

        public class TestCases
        {
            public void NestedStructPropertyAssignedThroughStructProperty(SessionSettings owner)
            {
                {|#0:owner.Scanning.Nested = new NestedSettings()|};
            }

            public void ParenthesizedStructPropertyReceiver(SessionSettings owner)
            {
                {|#1:(owner.Scanning).Threshold = 5|};
            }

            public void WrappedStructPropertyReceiver1(SessionSettings owner)
            {
                {|#2:owner.Scanning!.Threshold = 5|};
            }

            public void WrappedStructPropertyReceiver2(SessionSettings owner)
            {
                {|#3:((ScanSettings)owner.Scanning).Threshold = 5|};
            }
        }
        """, 4);

    [Fact]
    public Task IncrementAndDecrement_LoseTheWrite() => RunAsync("""
        public class TestCases
        {
            public void IncrementOrDecrementThroughStructProperty1(SessionSettings owner)
            {
                {|#0:owner.Scanning.Threshold++|};
            }

            public void IncrementOrDecrementThroughStructProperty2(SessionSettings owner)
            {
                {|#1:owner.Scanning.Threshold--|};
            }

            public void IncrementOrDecrementThroughStructProperty3(SessionSettings owner)
            {
                {|#2:++owner.Scanning.Threshold|};
            }

            public void IncrementOrDecrementThroughStructProperty4(SessionSettings owner)
            {
                {|#3:--owner.Scanning.Threshold|};
            }
        }
        """, 4);

    [Fact]
    public Task IndexerWrites_ReportOnlyWhenTheyMutateACopy() => RunAsync("""
        public class TestCases
        {
            public void IndexerAssignedThroughStructProperty(SessionSettings owner)
            {
                {|#0:owner.Scanning[0] = 5|};
            }

            public void MemberAssignedThroughStructSubscript(SessionSettings owner)
            {
                {|#1:owner.Scanning["a"].Depth = 7|};
            }

            private ScanSettings _settings = new ScanSettings();

            public void IndexerOnLocalOrFieldStruct(SessionSettings owner)
            {
                var copy = owner.Scanning;
                copy[0] = 5;
                _settings[1] = 6;
                copy.Threshold++;
            }
        }
        """, 2,
        (0, "this[]", "the Swift struct property 'Scanning'", IndexerWriteBackGuidance),
        (1, "Depth", "the subscript on the Swift struct 'ScanSettings'", SubscriptReceiverGuidance));

    [Fact]
    public Task AssignmentGuidance_DependsOnTheNumberOfCopiesAndAvailableSetters() => RunAsync("""
        public class TestCases
        {
            public void SingleLevelCopy(SessionSettings owner)
            {
                {|#0:owner.Scanning.Threshold = 5|};
            }

            public void GetOnlyStructProperty(SessionSettings owner)
            {
                {|#1:owner.Snapshot.Threshold = 5|};
            }

            public void ChainedCopies(SessionSettings owner)
            {
                {|#2:owner.Scanning.Nested.Depth = 7|};
            }
        }
        """, 3,
        (0, "Threshold", "the Swift struct property 'Scanning'", WriteBackGuidance),
        (1, "Threshold", "the Swift struct property 'Snapshot'", NoSetterGuidance),
        (2, "Depth", "the Swift struct property 'Nested'", ChainedGuidance));

    [Fact]
    public Task CallsOnPropertyCopies_AreDiagnosedAcrossContexts() => RunAsync("""
        public class TestCases
        {
            public void VoidMethodCalledThroughStructProperty(SessionSettings owner)
            {
                {|#0:owner.Scanning.Bump(1)|};
            }

            public void DiscardedResultMethodCalledThroughStructProperty(SessionSettings owner)
            {
                {|#1:owner.Scanning.Combine(1)|};
            }

            public void VoidMethodCalledInsideLambda(SessionSettings owner)
            {
                System.Action a = () => {|#2:owner.Scanning.Bump(1)|};
                a();
            }
        }
        """, 3,
        (0, "Bump", "the Swift struct property 'Scanning'", CallWriteBackGuidance));

    [Fact]
    public Task ConditionalAndAwaitedCalls_StillMutateAPropertyCopy() => RunAsync("""
        public class TestCases
        {
            public void ConditionallyCalledMethodThroughStructProperty(SessionSettings owner)
            {
                {|#0:owner.Scanning?.Bump(1)|};
            }

            public async System.Threading.Tasks.Task AwaitedMethodCalledThroughStructProperty(SessionSettings owner)
            {
                await {|#1:owner.Scanning.BumpAsync(1)|};
            }
        }
        """, 2,
        (0, "Bump", "the Swift struct property 'Scanning'", CallWriteBackGuidance));

    [Fact]
    public Task CallGuidance_DependsOnTheReceiverPath() => RunAsync("""
        public class TestCases
        {
            public void VoidMethodCalledThroughNestedStructProperty(SessionSettings owner)
            {
                {|#0:owner.Scanning.Nested.Touch()|};
            }

            public void VoidMethodCalledThroughGetOnlyStructProperty(SessionSettings owner)
            {
                {|#1:owner.Snapshot.Bump(1)|};
            }

            public void VoidMethodCalledThroughStructSubscript(SessionSettings owner)
            {
                {|#2:owner.Scanning["a"].Touch()|};
            }
        }
        """, 3,
        (0, "Touch", "the Swift struct property 'Nested'", ChainedGuidance),
        (1, "Bump", "the Swift struct property 'Snapshot'", NoSetterGuidance),
        (2, "Touch", "the subscript on the Swift struct 'ScanSettings'", SubscriptReceiverGuidance));

    [Fact]
    public Task ReadOnlyAndNonSwiftCalls_AreExempt() => RunAsync("""
        public class TestCases
        {
            public int MethodResultConsumed(SessionSettings owner)
            {
                var described = owner.Scanning.Describe();
                var pending = owner.Scanning.BumpAsync(1);
                return described.Length + owner.Scanning.Combine(1).Threshold + pending.Id;
            }

            public void DisposeOnStructProperty(SessionSettings owner)
            {
                owner.Scanning.Dispose();
            }

            public void ObjectOverrideCalledOnStructProperty(SessionSettings owner)
            {
                owner.Scanning.ToString();
                owner.Scanning.GetHashCode();
            }

            public void StaticMethodOnStructProjection()
            {
                ScanSettings.Create();
            }

            public void MethodCalledOnSwiftClassProperty(SessionSettings owner)
            {
                owner.Optics.Focus();
            }

            public void MethodCalledOnPlainCSharpOwnersProperty(PlainOwner owner)
            {
                owner.Scanning.Bump(1);
            }
        }
        """, 0);

    [Fact]
    public Task StoredValuesAndCopyWriteBack_AreExempt() => RunAsync("""
        public class TestCases
        {
            public void StructHeldInLocal(SessionSettings owner)
            {
                var copy = owner.Scanning;
                copy.ReturnInputImages = true;
            }

            private ScanSettings _settings = new ScanSettings();

            public void StructHeldInField()
            {
                _settings.ReturnInputImages = true;
                this._settings.Threshold = 4;
            }

            public void StructHeldInParameter(ScanSettings settings)
            {
                settings.ReturnInputImages = true;
            }

            public void MethodCalledOnLocalCopy(SessionSettings owner)
            {
                using var copy = owner.Scanning;
                copy.Bump(1);
                owner.Scanning = copy;
            }

            public void CopyModifyWriteBackIdiom(SessionSettings owner)
            {
                using var copy = owner.Scanning;
                copy.ReturnInputImages = true;
                copy.Threshold = 2;
                owner.Scanning = copy;
            }

            public void WholeValueAssignmentToStructProperty(SessionSettings owner, ScanSettings value)
            {
                owner.Scanning = value;
                SessionSettings.Shared = value;
            }
        }
        """, 0);

    [Fact]
    public Task WritesOutsideAByValueSwiftProperty_AreExempt() => RunAsync("""
        public class Inner
        {
            public int Value { get; set; }
        }

        public class Outer
        {
            public Inner Child { get; set; }
        }

        public class TestCases
        {
            public void WriteThroughRefReturningStructProperty(SessionSettings owner)
            {
                owner.Span.Location = 1;
                owner.ScanningByRef.Threshold = 5;
                owner.ScanningByRef.Bump(1);
            }

            public void SwiftClassPropertyReceiver(SessionSettings owner)
            {
                owner.Optics.Zoom = 3;
            }

            public void PlainCSharpOwnerOfStructProjection(PlainOwner owner)
            {
                owner.Scanning.ReturnInputImages = true;
            }

            public void MethodCallReceiver(SessionSettings owner)
            {
                owner.GetScanning().ReturnInputImages = true;
            }

            // A consumer can implement the protocol and return stored state.
            public void StructPropertyOnProtocolInterface(IScannable owner)
            {
                owner.Scanning.Threshold = 5;
            }

            public void NonSwiftTypes(Outer outer)
            {
                outer.Child.Value = 1;
            }
        }
        """, 0);

    // The numbered spans name every expected warning. Comparing the entire diagnostic set also
    // rejects extra warnings anywhere in the fixture, including the clean control methods.
    private static Task RunAsync(string source, int warnings,
        params (int Index, string Member, string Receiver, string Guidance)[] expectedGuidance)
    {
        var test = new AnalyzerTest { TestCode = MockTypes + "\n" + source };
        var guidanceByLocation = expectedGuidance.ToDictionary(g => g.Index);
        for (var i = 0; i < warnings; i++)
        {
            var diagnostic = new DiagnosticResult(SwiftStructWriteBackAnalyzer.DiagnosticId, DiagnosticSeverity.Warning)
                .WithLocation(i);
            if (guidanceByLocation.TryGetValue(i, out var guidance))
                diagnostic = diagnostic.WithArguments(guidance.Member, guidance.Receiver, guidance.Guidance);
            test.ExpectedDiagnostics.Add(diagnostic);
        }
        return test.RunAsync();
    }
}
