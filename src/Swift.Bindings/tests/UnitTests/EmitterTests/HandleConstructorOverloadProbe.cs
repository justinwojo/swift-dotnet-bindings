// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// Asks the C# compiler which constructor <c>new T(i)</c>, with an <c>int</c> argument, binds to when
/// the call sits in a different type of the binding's own assembly. That is where an SDK-direct
/// consumer's code lives, so any constructor the generator emits that is visible there competes with
/// the public initializers in overload resolution.
/// </summary>
/// <remarks>
/// The probe compiles the emitted type's handle-adopting constructor with its emitted modifiers next to
/// one public single-parameter constructor standing in for a Swift initializer. <c>SwiftHandle</c> is
/// lifted verbatim from the runtime's source, so its conversion operators are the ones that shipped.
/// </remarks>
internal static class HandleConstructorOverloadProbe
{
    internal static void AssertIntArgumentsBindToPublicInitializers(
        string emittedCSharp, IEnumerable<(string TypeName, string ParameterType)> cases)
    {
        var trees = new List<SyntaxTree>
        {
            CSharpSyntaxTree.ParseText($$"""
                namespace Swift.Runtime
                {
                    using System;
                    using System.ComponentModel;
                {{RuntimeSwiftHandleSource()}}
                }
                """, path: "SwiftHandle.cs")
        };
        var probes = new List<(SyntaxTree Tree, string ParameterType)>();
        var handleConstructors = CSharpSyntaxTree.ParseText(emittedCSharp).GetRoot().DescendantNodes()
            .OfType<ConstructorDeclarationSyntax>()
            .Where(ctor => ctor.ParameterList.Parameters.Count == 1
                && ctor.ParameterList.Parameters[0].Type is { } type
                && type.ToString().Split('.').Last() == "SwiftHandle")
            .ToLookup(ctor => ctor.Identifier.Text, StringComparer.Ordinal);

        foreach (var (typeName, parameterType) in cases)
        {
            var caseName = $"{typeName}({parameterType})";
            var handleCtors = handleConstructors[typeName].ToArray();
            Assert.True(handleCtors.Length > 0,
                $"{caseName}: no emitted SwiftHandle constructor to test.");

            var stubCtors = string.Join("\n", handleCtors.Select(c =>
                $"        {string.Join(" ", c.Modifiers.Select(m => m.Text).Where(m => m != "unsafe"))} {typeName}(global::Swift.Runtime.SwiftHandle handle) {{ }}"));
            var source = $$"""
                namespace Probe{{probes.Count}}
                {
                    public class {{typeName}}
                    {
                        public {{typeName}}({{parameterType}} value) { }
                {{stubCtors}}
                    }

                    public static class Consumer
                    {
                        public static object Make(int i) => new {{typeName}}(i);
                    }
                }
                """;

            var tree = CSharpSyntaxTree.ParseText(source, path: caseName);
            trees.Add(tree);
            probes.Add((tree, parameterType));
        }

        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator).Select(p => MetadataReference.CreateFromFile(p));
        var compilation = CSharpCompilation.Create("HandleCtorProbe",
            trees, references, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        var errors = compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();
        Assert.True(errors.Length == 0, string.Join(Environment.NewLine, errors.Select(error => error.ToString())));

        foreach (var (tree, parameterType) in probes)
        {
            var creation = tree.GetRoot().DescendantNodes().OfType<ObjectCreationExpressionSyntax>().Single();
            var bound = compilation.GetSemanticModel(tree).GetSymbolInfo(creation).Symbol as IMethodSymbol;
            var actualType = bound?.Parameters.Single().Type.ToDisplayString();
            Assert.True(actualType == parameterType && bound!.DeclaredAccessibility == Accessibility.Public,
                $"{tree.FilePath}: new T(i) should bind to the public {parameterType} initializer, bound to {bound?.ToDisplayString() ?? "<none>"}.");
        }
    }

    private static string RuntimeSwiftHandleSource()
    {
        var path = Path.Combine(FindRepoRoot(), "src", "Swift.Runtime", "src", "Swift", "Runtime", "SwiftHandle.cs");
        var declaration = CSharpSyntaxTree.ParseText(File.ReadAllText(path)).GetRoot().DescendantNodes()
            .OfType<StructDeclarationSyntax>()
            .Single(s => s.Identifier.Text == "SwiftHandle");
        return declaration.ToFullString();
    }

    private static string FindRepoRoot()
    {
        for (var dir = AppContext.BaseDirectory; dir != null; dir = Path.GetDirectoryName(dir))
        {
            if (File.Exists(Path.Combine(dir, "SwiftBindings.sln")))
                return dir;
        }
        throw new InvalidOperationException("Repository root (SwiftBindings.sln) not found above " + AppContext.BaseDirectory);
    }
}
