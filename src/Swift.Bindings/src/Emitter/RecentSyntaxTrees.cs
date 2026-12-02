// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace BindingsGeneration;

/// <summary>
/// Parses emitted C# once for the passes that read the same text one after another. A module's
/// output goes through several syntax passes in a row — the qualifier's declared-name scan, type
/// hierarchy and rewrite read the same pre-qualification text, and the transition ledger, the bridge
/// routing and the guards read the same qualified text — and each used to parse it again, which on a
/// large module was tens of seconds of parsing and the garbage that came with it.
/// <para>
/// A parse is reused only for the very same string instance under equal options. A string cannot
/// change, and <see cref="CSharpSyntaxTree.ParseText(string, CSharpParseOptions?, string, System.Text.Encoding?, System.Threading.CancellationToken)"/>
/// is a function of its text and options, so the tree handed back is the tree a fresh parse would
/// build; a syntax tree is immutable, so its readers cannot affect one another. Only the most recent
/// few parses are kept, so a superseded module's trees are let go as the next module is parsed; the
/// last ones stay until then.
/// </para>
/// </summary>
internal static class RecentSyntaxTrees
{
    /// <summary>
    /// Enough for the qualifier's two conditional-compilation parses of one text to be handed back
    /// to each of its three passes, and for the bridge routing's tree of a text to be handed back to
    /// the guards when routing leaves the text unchanged; little enough that superseded module-sized
    /// trees are let go.
    /// </summary>
    internal const int Capacity = 2;

    private sealed record Entry(string Source, CSharpParseOptions Options, SyntaxTree Tree);

    private static readonly object s_gate = new();
    private static readonly LinkedList<Entry> s_recent = new();

    /// <summary>
    /// The tree of <paramref name="source"/> under <paramref name="options"/>: a recent parse of this
    /// same string instance under equal options, or a fresh one.
    /// </summary>
    public static SyntaxTree Parse(string source, CSharpParseOptions options)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(options);

        lock (s_gate)
        {
            for (var node = s_recent.First; node is not null; node = node.Next)
            {
                if (ReferenceEquals(node.Value.Source, source) && node.Value.Options.Equals(options))
                {
                    s_recent.Remove(node);
                    s_recent.AddFirst(node);
                    return node.Value.Tree;
                }
            }
        }

        var tree = CSharpSyntaxTree.ParseText(source, options);
        lock (s_gate)
        {
            // Another thread may have parsed the same text meanwhile; keep one entry for it.
            for (var node = s_recent.First; node is not null; node = node.Next)
            {
                if (ReferenceEquals(node.Value.Source, source) && node.Value.Options.Equals(options))
                {
                    s_recent.Remove(node);
                    break;
                }
            }
            s_recent.AddFirst(new Entry(source, options, tree));
            while (s_recent.Count > Capacity)
                s_recent.RemoveLast();
        }
        return tree;
    }

    /// <summary>
    /// The trees of <paramref name="sources"/> under <paramref name="options"/>, one per source and no
    /// two the same instance, as a compilation requires: a source that is the same string as an
    /// earlier one (two empty files read from disk, say) gets a parse of its own.
    /// </summary>
    public static List<SyntaxTree> ParseEach(IReadOnlyList<string> sources, CSharpParseOptions options)
    {
        var trees = new List<SyntaxTree>(sources.Count);
        var seen = new HashSet<SyntaxTree>(ReferenceEqualityComparer.Instance);
        foreach (var source in sources)
        {
            var tree = Parse(source, options);
            trees.Add(seen.Add(tree) ? tree : CSharpSyntaxTree.ParseText(source, options));
        }
        return trees;
    }

    /// <summary>Drops every kept parse (tests).</summary>
    public static void Clear()
    {
        lock (s_gate)
            s_recent.Clear();
    }
}
