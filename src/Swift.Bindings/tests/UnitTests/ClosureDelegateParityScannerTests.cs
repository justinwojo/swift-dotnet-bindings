// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

// The model under test carries its own `#nullable enable`, so the annotations below are opted into
// locally rather than inherited from this project's Nullable=disable.
#nullable enable

using System.Linq;
using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// Tests for <see cref="ClosureDelegateParityScanner"/> — the decision model behind
/// <c>nuke binding-tests --compile-only</c>'s closure delegate-type parity gate.
///
/// <para>The gate needs freshly-generated bindings on disk, but the scan itself is a pure function
/// over C# text: pull every <c>GetDelegateFrom(Boxed)Context&lt;T&gt;</c> cast, pull the file's
/// remaining <c>Action</c>/<c>Func</c> types, and report any cast the public surface never declares.
/// Three things in that must not drift and are testable here — the bracket matching has to survive
/// nested generic arguments (a naive scan stops at the first <c>&gt;</c> and compares a truncated
/// type), the normalization has to collapse the qualification and whitespace spellings the emitter
/// uses interchangeably at the two sites, and the cast's own type argument has to be excised from
/// the surface it is compared against or every cast trivially matches itself.</para>
/// </summary>
public class ClosureDelegateParityScannerTests
{
    [Fact]
    public void MixedCasts_ReportTheExactMismatches()
    {
        const string source = """
            public virtual void Deliver(Action<SwiftResult<SwiftOptional<ExistentialContainer0>, ExistentialContainer1>> completion) { }
            public virtual void Emit(Action<SwiftArray<double>> sink) { }
            public virtual void Run(Action<int> completion) { }

            var nested = SwiftClosureMarshaller.GetDelegateFromContext<global::System.Action<Swift.SwiftResult<Swift.SwiftOptional<ExistentialContainer0>, Swift.Foundation.AnyError>>>(ctx);
            var boxed = SwiftClosureMarshaller.GetDelegateFromBoxedContext<global::System.Action<IReadOnlyList<double>>>(ctx);
            var matches = SwiftClosureMarshaller.GetDelegateFromContext<global::System.Action<int>>(ctx);
            """;

        var verdict = ClosureDelegateParityScanner.ScanFile("Sample.cs", source);

        Assert.False(verdict.Passed);
        Assert.Equal(3, verdict.CastCount);
        Assert.Equal(1, verdict.FilesWithCasts);
        Assert.Equal(new[]
        {
            ("Sample.cs", "Action<SwiftResult<SwiftOptional<ExistentialContainer0>,Foundation.AnyError>>"),
            ("Sample.cs", "Action<IReadOnlyList<double>>"),
        }, verdict.Mismatches.Select(mismatch => (mismatch.File, mismatch.NormalizedCastType)));
    }

    /// <summary>
    /// The cast's own type argument must not count as public surface. If it did, every cast would
    /// match itself and the gate would be permanently green.
    /// </summary>
    [Fact]
    public void CastTypeArgument_DoesNotSatisfyItself()
    {
        const string source =
            "var d = SwiftClosureMarshaller.GetDelegateFromContext<global::System.Action<Swift.SwiftArray<double>>>(ctx);";

        var verdict = ClosureDelegateParityScanner.ScanFile("Sample.cs", source);

        Assert.False(verdict.Passed);
    }

    [Fact]
    public void MatchingCasts_AcceptNestedNullableAndBareDelegates()
    {
        const string source = """
            public virtual void Deliver(Action<SwiftResult<SwiftOptional<ExistentialContainer0>, Foundation.AnyError>> completion) { }
            public virtual void Emit(Action<SwiftDictionary<string, int>> sink) { }
            public virtual void Wait(global::System.Action<int>? sink) { }
            public virtual void Run(global::System.Action cb) { }

            var nested = SwiftClosureMarshaller.GetDelegateFromContext<global::System.Action<Swift.SwiftResult<Swift.SwiftOptional<ExistentialContainer0>, Swift.Foundation.AnyError>>>(ctx);
            var spaced = SwiftClosureMarshaller.GetDelegateFromContext<global::System.Action<Swift.SwiftDictionary<string,int>>>(ctx);
            var nullable = SwiftClosureMarshaller.GetDelegateFromContext<global::System.Action<int>>(ctx);
            var bare = SwiftClosureMarshaller.GetDelegateFromContext<global::System.Action>(ctx);
            """;

        var verdict = ClosureDelegateParityScanner.ScanFile("Sample.cs", source);

        Assert.True(verdict.Passed, string.Join(", ", verdict.Mismatches.Select(mismatch => mismatch.CastType)));
        Assert.Equal(4, verdict.CastCount);
        Assert.Equal(1, verdict.FilesWithCasts);
    }

    /// <summary>A file with no trampoline at all contributes nothing rather than failing.</summary>
    [Fact]
    public void FileWithoutCasts_ContributesNothing()
    {
        var verdict = ClosureDelegateParityScanner.ScanFile(
            "Sample.cs",
            "public virtual void Plain( global::System.Action<int> cb) { }");

        Assert.True(verdict.Passed);
        Assert.Equal(0, verdict.CastCount);
        Assert.Equal(0, verdict.FilesWithCasts);
    }

    /// <summary>
    /// Judgement is per-file. A delegate type that exists only in some OTHER generated file does not
    /// excuse a cast here — the two halves of one closure are always emitted into the same file.
    /// </summary>
    [Fact]
    public void SurfaceFromAnotherFile_DoesNotExcuseACast()
    {
        var verdict = ClosureDelegateParityScanner.Scan(new[]
        {
            ("Other.cs", "public virtual void Emit( global::System.Action<Swift.SwiftArray<double>> sink) { }"),
            ("Sample.cs", "var d = SwiftClosureMarshaller.GetDelegateFromContext<global::System.Action<Swift.SwiftArray<double>>>(ctx);"),
        });

        Assert.False(verdict.Passed);
        Assert.Equal("Sample.cs", Assert.Single(verdict.Mismatches).File);
    }
}
