// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;

namespace BindingsGeneration.Tests
{
    /// <summary>The kept parses are process-wide, so these tests run alone.</summary>
    [CollectionDefinition(Name, DisableParallelization = true)]
    public sealed class RecentSyntaxTreesCollection
    {
        public const string Name = "RecentSyntaxTrees";
    }

    /// <summary>
    /// A parse is handed back again only for the very same string under equal options, it is the tree
    /// a fresh parse builds, and only the most recent parses are kept.
    /// </summary>
    [Collection(RecentSyntaxTreesCollection.Name)]
    public class RecentSyntaxTreesTests
    {
        private static readonly CSharpParseOptions Options = new(LanguageVersion.Preview);

        // A fresh instance each call, so no test shares a string with another by interning.
        private static string Source(string body) => new(("namespace N { " + body + " }").ToCharArray());

        [Fact]
        public void Parse_SameStringAndOptions_HandsBackTheSameTree()
        {
            RecentSyntaxTrees.Clear();
            var source = Source("class A { }");

            var first = RecentSyntaxTrees.Parse(source, Options);
            var second = RecentSyntaxTrees.Parse(source, new CSharpParseOptions(LanguageVersion.Preview));

            Assert.Same(first, second);
        }

        [Fact]
        public void Parse_BuildsTheTreeAFreshParseBuilds()
        {
            RecentSyntaxTrees.Clear();
            var source = Source("#if X\n class A { }\n#else\n class B { }\n#endif\n /// <summary>doc</summary>\n class C { }");
            foreach (var options in new[] { Options, Options.WithPreprocessorSymbols("X"), Options.WithDocumentationMode(DocumentationMode.None) })
            {
                var reused = RecentSyntaxTrees.Parse(source, options);
                reused = RecentSyntaxTrees.Parse(source, options);
                var fresh = CSharpSyntaxTree.ParseText(source, options);

                Assert.True(fresh.IsEquivalentTo(reused, topLevel: false));
                Assert.Equal(fresh.GetRoot().ToFullString(), reused.GetRoot().ToFullString());
                Assert.Equal(options, reused.Options);
            }
        }

        [Fact]
        public void Parse_EqualTextInAnotherString_IsParsedAgain()
        {
            RecentSyntaxTrees.Clear();
            var first = Source("class A { }");
            var second = Source("class A { }");
            Assert.NotSame(first, second);

            Assert.NotSame(RecentSyntaxTrees.Parse(first, Options), RecentSyntaxTrees.Parse(second, Options));
        }

        [Fact]
        public void Parse_OtherOptions_IsParsedUnderThoseOptions()
        {
            RecentSyntaxTrees.Clear();
            var source = Source("#if X\n class A { }\n#else\n class B { }\n#endif");

            var withX = RecentSyntaxTrees.Parse(source, Options.WithPreprocessorSymbols("X"));
            var withoutX = RecentSyntaxTrees.Parse(source, Options);

            Assert.NotSame(withX, withoutX);
            Assert.Equal(["A"], Declared(withX));
            Assert.Equal(["B"], Declared(withoutX));
        }

        [Fact]
        public void Parse_KeepsOnlyTheMostRecentParses()
        {
            RecentSyntaxTrees.Clear();
            var sources = Enumerable.Range(0, RecentSyntaxTrees.Capacity + 1).Select(i => Source($"class T{i} {{ }}")).ToArray();
            var trees = sources.Select(s => RecentSyntaxTrees.Parse(s, Options)).ToArray();

            // The oldest was let go; every later one is still handed back.
            for (var i = sources.Length - 1; i >= 1; i--)
                Assert.Same(trees[i], RecentSyntaxTrees.Parse(sources[i], Options));
            Assert.NotSame(trees[0], RecentSyntaxTrees.Parse(sources[0], Options));
        }

        [Fact]
        public void Parse_AReuseKeepsTheTreeRecent()
        {
            RecentSyntaxTrees.Clear();
            var kept = Source("class Kept { }");
            var tree = RecentSyntaxTrees.Parse(kept, Options);
            for (var i = 0; i < RecentSyntaxTrees.Capacity * 2; i++)
            {
                RecentSyntaxTrees.Parse(Source($"class T{i} {{ }}"), Options);
                Assert.Same(tree, RecentSyntaxTrees.Parse(kept, Options));
            }
        }

        [Fact]
        public void ParseEach_TheSameStringTwice_GivesEachItsOwnTree()
        {
            RecentSyntaxTrees.Clear();
            var shared = Source("class A { }");
            var other = Source("class B { }");

            var trees = RecentSyntaxTrees.ParseEach([shared, other, shared], Options);

            Assert.Equal(3, trees.Count);
            Assert.Equal(3, trees.Distinct(ReferenceEqualityComparer.Instance).Count());
            Assert.All(trees, t => Assert.Equal(Options, t.Options));
            Assert.Equal(shared, trees[2].GetRoot().ToFullString());
            // A compilation accepts them: it refuses a tree it already holds.
            CSharpCompilation.Create("C", trees);
        }

        private static string[] Declared(SyntaxTree tree) =>
            tree.GetRoot().DescendantNodes().OfType<ClassDeclarationSyntax>().Select(c => c.Identifier.ValueText).ToArray();
    }
}
