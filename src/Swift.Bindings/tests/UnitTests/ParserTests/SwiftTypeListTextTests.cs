// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// Tests for the consolidated Swift type-list text splitters (Finding 49 grammar centralization).
/// <see cref="SwiftTypeListText.SplitTopLevelParameters"/> is the single implementation the
/// per-class <c>SplitParameters</c> clones delegate to; these tests pin the arrow-guard and
/// bracket/string-literal behavior the weaker clones previously lacked, plus the where-clause
/// splitter <see cref="SwiftTypeListText.SplitTopLevelCommas"/>, which must keep a tuple, collection
/// or function target's inner commas in its clause.
/// </summary>
public class SwiftTypeListTextTests
{
    [Theory]
    // The closure arrow must leave top-level comma depth unchanged.
    [InlineData("value: T, transform: (T) -> U, flag: Bool", new[] { "value: T", "transform: (T) -> U", "flag: Bool" })]
    [InlineData("a: Swift.Dictionary<Swift.String, Swift.Int>, b: Bool", new[] { "a: Swift.Dictionary<Swift.String, Swift.Int>", "b: Bool" })]
    [InlineData("handler: (Swift.Int, Swift.String) -> Swift.Bool, value: [Swift.Int]", new[] { "handler: (Swift.Int, Swift.String) -> Swift.Bool", "value: [Swift.Int]" })]
    [InlineData("a: Swift.String = \"x, y\", b: Swift.Int", new[] { "a: Swift.String = \"x, y\"", "b: Swift.Int" })]
    [InlineData("x: Swift.Int", new[] { "x: Swift.Int" })]
    [InlineData("", new[] { "" })]
    public void SplitTopLevelParameters_KeepsNestedAndQuotedCommasInTheirParameter(string input, string[] expected)
    {
        Assert.Equal(expected, SwiftTypeListText.SplitTopLevelParameters(input).Select(part => part.Trim()));
    }

    [Theory]
    [InlineData("(Swift.Int) -> Swift.Bool", 12)]
    [InlineData("-> Swift.Int", 0)]
    [InlineData("async throws -> Swift.Int", 13)]
    [InlineData("Swift.Int", -1)]
    [InlineData("Swift.Dictionary<Swift.String, () -> Swift.Int>", -1)]
    [InlineData("(A) -> (B) -> C", 4)]
    public void IndexOfTopLevelArrow_FindsFirstUnnestedArrow(string input, int expected)
    {
        Assert.Equal(expected, SwiftTypeListText.IndexOfTopLevelArrow(input));
    }

    [Theory]
    [InlineData("KeyPath<Intent, Parameter>, Foo", new[] { "KeyPath<Intent, Parameter>", "Foo" })]
    // A same-type clause can pin an associated type to a tuple, array, dictionary or function type,
    // whose inner commas belong to the clause.
    [InlineData("(A, B), C", new[] { "(A, B)", "C" })]
    [InlineData("τ_0_0 : Swift.Collection, τ_0_0.Element == (Swift.Int, Swift.Int)", new[] { "τ_0_0 : Swift.Collection", "τ_0_0.Element == (Swift.Int, Swift.Int)" })]
    [InlineData("τ_0_0.Element == [Swift.String : (Swift.Int, Swift.Int)], τ_0_1 : M.P", new[] { "τ_0_0.Element == [Swift.String : (Swift.Int, Swift.Int)]", "τ_0_1 : M.P" })]
    // The `>` of a function arrow closes nothing.
    [InlineData("τ_0_0.Handler == (Swift.Int, Swift.Int) -> Swift.Int, τ_0_1 : M.P", new[] { "τ_0_0.Handler == (Swift.Int, Swift.Int) -> Swift.Int", "τ_0_1 : M.P" })]
    [InlineData("τ_0_0.Box == M.Box<(Swift.Int) -> Swift.Int, Swift.Int>, τ_0_1 : M.P", new[] { "τ_0_0.Box == M.Box<(Swift.Int) -> Swift.Int, Swift.Int>", "τ_0_1 : M.P" })]
    public void SplitTopLevelCommas_KeepsNestedCommasInTheirClause(string input, string[] expected)
    {
        Assert.Equal(expected, SwiftTypeListText.SplitTopLevelCommas(input).Select(part => part.Trim()));
    }
}
