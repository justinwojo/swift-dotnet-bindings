// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// The harness keeps a wrapper compiled alongside the generator only when its key equals the key of
/// the compile it would run, so every input that decides the library must move the key.
/// </summary>
public sealed class WrapperBuildKeyTests
{
    public sealed record Inputs(
        List<(string Name, string Content)> Swift,
        List<(string Name, byte[] Content)> Assembly,
        string Arguments,
        List<string> SearchTrees,
        string Toolchain)
    {
        public string Key() => WrapperBuildKey.Compute(Swift, Assembly, Arguments, SearchTrees, Toolchain);
    }

    static Inputs Baseline() => new(
        new() { ("Lib.Wrapper.swift", "@_cdecl(\"f\") public func f() {}\n"), ("Lib.Extra.swift", "public struct S {}\n") },
        new() { ("Lib.arm64.s", Encoding.UTF8.GetBytes(".text\n")), ("Lib.WrapperIdentity.s", Encoding.UTF8.GetBytes(".data\n")) },
        "-emit-library -module-name SwiftBindings -o /b/SwiftBindings /b/src/Lib.Wrapper.swift",
        new() { "AAAA", "BBBB" },
        "/x/swiftc\n/Applications/Xcode.app/Contents/Developer");

    [Fact]
    public void IdenticalInputs_HaveOneKey()
    {
        Assert.Equal(Baseline().Key(), Baseline().Key());
        Assert.Matches("^[0-9A-F]{64}$", Baseline().Key());
    }

    public static IEnumerable<object[]> Changes() => new (string Name, Func<Inputs, Inputs> Change)[]
    {
        ("a Swift source's text", i => i with { Swift = [i.Swift[0] with { Content = i.Swift[0].Content + " " }, i.Swift[1]] }),
        ("a Swift source's name", i => i with { Swift = [i.Swift[0] with { Name = "Other.swift" }, i.Swift[1]] }),
        ("the Swift source order", i => i with { Swift = [i.Swift[1], i.Swift[0]] }),
        ("a Swift source added", i => i with { Swift = [.. i.Swift, ("Lib.More.swift", "")] }),
        ("a Swift source removed", i => i with { Swift = [i.Swift[0]] }),
        ("a thunk source's bytes", i => i with { Assembly = [i.Assembly[0] with { Content = Encoding.UTF8.GetBytes(".text\nnop\n") }, i.Assembly[1]] }),
        ("a thunk source's name", i => i with { Assembly = [i.Assembly[0] with { Name = "Lib.x86_64.s" }, i.Assembly[1]] }),
        ("a thunk source removed", i => i with { Assembly = [i.Assembly[0]] }),
        ("a compile argument", i => i with { Arguments = i.Arguments + " -strict-concurrency=minimal" }),
        ("a framework tree", i => i with { SearchTrees = ["AAAA", "BBBC"] }),
        ("a framework tree removed", i => i with { SearchTrees = ["AAAA"] }),
        ("the toolchain", i => i with { Toolchain = "/x/swiftc\n/Applications/Xcode-27.app/Contents/Developer" }),
    }.Select(c => new object[] { c.Name, c.Change });

    [Theory]
    [MemberData(nameof(Changes))]
    public void EveryInputMovesTheKey(string input, Func<Inputs, Inputs> change)
    {
        Assert.False(Baseline().Key() == change(Baseline()).Key(), $"changing {input} kept the key");
    }

    [Fact]
    public void FieldBoundariesCannotShift()
    {
        // Text moved between a name and its content, or between two sources, is a different input set.
        var a = WrapperBuildKey.Compute([("ab", "c")], [], "", [], "");
        var b = WrapperBuildKey.Compute([("a", "bc")], [], "", [], "");
        var c = WrapperBuildKey.Compute([("a", "b"), ("c", "")], [], "", [], "");
        Assert.Equal(3, new[] { a, b, c }.Distinct().Count());

        // A Swift source and a thunk source with the same name and bytes are not interchangeable.
        var swift = WrapperBuildKey.Compute([("x", "y")], [], "", [], "");
        var asm = WrapperBuildKey.Compute([], [("x", Encoding.UTF8.GetBytes("y"))], "", [], "");
        Assert.NotEqual(swift, asm);
    }
}
