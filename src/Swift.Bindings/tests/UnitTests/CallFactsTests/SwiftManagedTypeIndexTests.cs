// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;

namespace BindingsGeneration.Tests.CallFactsTests;

public sealed class SwiftManagedTypeIndexTests
{
    private const string Source = """
        global using System.Runtime.InteropServices;
        global using Alias = System.Collections.Generic.List<int>;
        using System;
        namespace Outer
        {
            using System.Text;
            public enum Top : byte { A }
            public delegate void TopCallback(int value);
            namespace Inner
            {
                public struct Holder
                {
                    public int Value;
                    public struct Nested { public long Wide; }
                    public enum Kind : ushort { One }
                    public delegate int Callback();
                    public class Box
                    {
                        public record Entry(int Id);
                        public record struct Pair(int A, int B);
                        public interface IShape { }
                        public void Run()
                        {
                            Func<int> f = () => { int Local() => 1; return Local(); };
                            var created = new { Value = 1 };
                        }
                        public int Property { get { return 0; } }
                    }
                }
            }
        }
        """;

    private static SyntaxNode Root() => CSharpSyntaxTree.ParseText(Source, new CSharpParseOptions(LanguageVersion.Preview)).GetRoot();

    private static bool IsIndexed(SyntaxNode node) =>
        node is UsingDirectiveSyntax or BaseTypeDeclarationSyntax or DelegateDeclarationSyntax;

    [Fact]
    public void DeclarationSpine_HoldsEveryDeclarationAFullWalkFinds_InTheSameOrder()
    {
        var root = Root();

        var everywhere = root.DescendantNodes().Where(IsIndexed).ToList();
        var spine = SwiftManagedTypeIndex.DeclarationSpine(root).Where(IsIndexed).ToList();

        Assert.Equal(14, everywhere.Count);
        Assert.Equal(everywhere, spine);
    }

    [Fact]
    public void DeclarationSpine_DoesNotWalkIntoBodies()
    {
        var spine = SwiftManagedTypeIndex.DeclarationSpine(Root());

        Assert.DoesNotContain(spine, node => node is StatementSyntax or ExpressionSyntax and not TypeSyntax);
        Assert.Contains(spine, node => node is MethodDeclarationSyntax);
    }

    [Fact]
    public void Add_IndexesNestedTypesEnumsDelegatesAndGlobalUsings()
    {
        var index = new SwiftManagedTypeIndex();
        index.Add(Root());

        Assert.True(index.TryGetStruct("Outer.Inner.Holder", out _));
        Assert.True(index.TryGetStruct("Outer.Inner.Holder.Nested", out _));
        Assert.True(index.TryGetEnum("Outer.Top", out var top));
        Assert.Equal("byte", top);
        Assert.True(index.TryGetEnum("Outer.Inner.Holder.Kind", out var kind));
        Assert.Equal("ushort", kind);
        Assert.True(index.IsReference("Outer.TopCallback"));
        Assert.True(index.IsReference("Outer.Inner.Holder.Callback"));
        Assert.True(index.IsReference("Outer.Inner.Holder.Box"));
        Assert.True(index.IsReference("Outer.Inner.Holder.Box.Entry"));
        Assert.True(index.IsReference("Outer.Inner.Holder.Box.IShape"));
        Assert.Equal(new[] { "Alias=System.Collections.Generic.List<int>", "System.Runtime.InteropServices" }, index.GlobalUsings);
    }
}
