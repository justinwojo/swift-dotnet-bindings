// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// A <c>ValueTuple</c> (a C# tuple) is laid out automatically, so no engine but Mono can marshal one
/// across a native transition: CoreCLR throws <c>MarshalDirectiveException</c> at the call and
/// NativeAOT compiles the import into a stub that throws. The simulator runs Mono, so a tuple that
/// reaches a native signature passes the everyday gate and fails only on the host and device lanes.
/// This sweep reads every native signature the generated BindingTests corpus declares (imports,
/// <c>UnmanagedCallersOnly</c> callbacks, unmanaged function pointers and delegates) and fails on any
/// tuple passed or returned by value.
/// </summary>
public class NativeSignatureTupleCorpusTests
{
    [SkippableFact]
    [Trait("Category", GeneratedBindingsOutputRequirement.TraitCategory)]
    public void NoNativeSignatureInTheCorpus_CarriesATupleByValue()
    {
        var outputDir = Path.Combine(LocateRepoRoot(), "BindingTests", "output");
        var corpus = Directory.Exists(outputDir)
            ? Directory.EnumerateFiles(outputDir, "*.cs", SearchOption.TopDirectoryOnly).ToList()
            : new List<string>();
        GeneratedBindingsOutputRequirement.SkipUnlessAvailable(corpus.Count > 0,
            $"Generated bindings corpus not found under {outputDir}");

        int imports = 0, callbacks = 0, pointers = 0;
        var violations = new List<string>();
        foreach (var file in corpus.OrderBy(f => f, System.StringComparer.Ordinal))
        {
            var root = CSharpSyntaxTree.ParseText(File.ReadAllText(file)).GetRoot();
            foreach (var problem in Scan(root, ref imports, ref callbacks, ref pointers))
                violations.Add($"{Path.GetFileName(file)} {problem}");
        }

        // The scan must have read real signatures, or an empty result proves nothing.
        Assert.True(imports > 0, "The corpus declares no native import; the scan read nothing.");
        Assert.True(callbacks > 0, "The corpus declares no UnmanagedCallersOnly callback; the scan read nothing.");
        Assert.True(pointers > 0, "The corpus declares no unmanaged function pointer; the scan read nothing.");
        Assert.True(violations.Count == 0,
            $"Native signatures carrying a tuple by value ({violations.Count}):\n  " + string.Join("\n  ", violations));
    }

    [Theory]
    [InlineData("[LibraryImport(\"lib\")] static partial (int, int) F();", 1)]
    [InlineData("[DllImport(\"lib\")] static extern System.ValueTuple<int, int> F();", 1)]
    [InlineData("[DllImport(\"lib\")] static extern void F(global::System.ValueTuple<nint, nint> pair);", 1)]
    [InlineData("[UnmanagedCallersOnly] static void F((int, int) pair) { }", 1)]
    [InlineData("static delegate* unmanaged[Swift]<(int, int)> P;", 1)]
    [InlineData("[LibraryImport(\"lib\")] static partial void F(System.ValueTuple<int, int>* pair);", 0)]
    [InlineData("[LibraryImport(\"lib\")] static partial PairCarrier F();", 0)]
    [InlineData("static (int, int) NotNative() => default;", 0)]
    [InlineData("static delegate*<(int, int)> Managed;", 0)]
    public void Scan_FlagsTuplesByValueOnlyOnNativeSignatures(string member, int expected)
    {
        var root = CSharpSyntaxTree.ParseText($"unsafe partial class C {{ {member} }}").GetRoot();
        int imports = 0, callbacks = 0, pointers = 0;

        Assert.Equal(expected, Scan(root, ref imports, ref callbacks, ref pointers).Count);
    }

    private static List<string> Scan(SyntaxNode root, ref int imports, ref int callbacks, ref int pointers)
    {
        var problems = new List<string>();
        foreach (var method in root.DescendantNodes().OfType<MethodDeclarationSyntax>())
        {
            bool isImport = HasAttribute(method.AttributeLists, "DllImport", "LibraryImport");
            bool isCallback = HasAttribute(method.AttributeLists, "UnmanagedCallersOnly");
            if (!isImport && !isCallback)
                continue;
            if (isImport) imports++; else callbacks++;
            var types = method.ParameterList.Parameters.Select(p => p.Type).Prepend(method.ReturnType);
            if (types.Any(t => t is not null && CarriesTupleByValue(t)))
                problems.Add($"{(isImport ? "import" : "callback")} {method.Identifier.Text}{method.ParameterList}: {method.ReturnType}");
        }
        foreach (var pointer in root.DescendantNodes().OfType<FunctionPointerTypeSyntax>())
        {
            if (pointer.CallingConvention?.ManagedOrUnmanagedKeyword.IsKind(SyntaxKind.UnmanagedKeyword) != true)
                continue;
            pointers++;
            if (pointer.ParameterList.Parameters.Any(p => CarriesTupleByValue(p.Type)))
                problems.Add($"function pointer {pointer}");
        }
        foreach (var @delegate in root.DescendantNodes().OfType<DelegateDeclarationSyntax>())
        {
            if (!HasAttribute(@delegate.AttributeLists, "UnmanagedFunctionPointer"))
                continue;
            var types = @delegate.ParameterList.Parameters.Select(p => p.Type).Prepend(@delegate.ReturnType);
            if (types.Any(t => t is not null && CarriesTupleByValue(t)))
                problems.Add($"delegate {@delegate.Identifier.Text}{@delegate.ParameterList}");
        }
        return problems;
    }

    private static bool HasAttribute(SyntaxList<AttributeListSyntax> lists, params string[] names) =>
        lists.SelectMany(l => l.Attributes).Any(a =>
        {
            var name = a.Name.ToString();
            var simple = name[(name.LastIndexOf('.') + 1)..];
            if (simple.EndsWith("Attribute", System.StringComparison.Ordinal))
                simple = simple[..^"Attribute".Length];
            return names.Contains(simple);
        });

    // A tuple anywhere in the type, except behind a pointer (an address the engine does not marshal).
    private static bool CarriesTupleByValue(TypeSyntax type) =>
        type.DescendantNodesAndSelf(n => n is not PointerTypeSyntax).Any(n =>
            n is TupleTypeSyntax or GenericNameSyntax { Identifier.Text: "ValueTuple" });

    private static string LocateRepoRoot()
    {
        var dir = new DirectoryInfo(System.AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "SwiftBindings.sln")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        return dir!.FullName;
    }
}
