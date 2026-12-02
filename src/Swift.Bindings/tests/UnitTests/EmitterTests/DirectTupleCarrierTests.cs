// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using System;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Reflection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// A tuple a direct Swift-convention import returns by value is declared as a sequential
/// struct of its elements, since a <c>ValueTuple</c> is laid out automatically and only Mono marshals
/// one. These pin which tuple results get a carrier, that the import alone changes (the wrapper keeps
/// the tuple), and that the declared carrier compiles, converts to the tuple and is returned across a
/// native transition on CoreCLR, which the unit tests run on.
/// </summary>
public class DirectTupleCarrierTests
{
    [Theory]
    [InlineData(new[] { "Swift.Int32", "Swift.Int32" }, true)]
    [InlineData(new[] { "Swift.Int", "Swift.UInt" }, true)]
    [InlineData(new[] { "Swift.Int32", "Swift.Int64" }, true)]           // padded to 16
    [InlineData(new[] { "Swift.Int8", "Swift.Int8", "Swift.Int" }, true)]  // 16
    [InlineData(new[] { "Swift.Int8", "Swift.Int", "Swift.Int8" }, false)] // 24 once padded
    [InlineData(new[] { "Swift.Int", "Swift.Int", "Swift.Int" }, false)]   // three words
    [InlineData(new[] { "Swift.Double", "Swift.Double" }, false)]
    [InlineData(new[] { "Swift.Float", "Swift.Int32" }, false)]
    [InlineData(new[] { "Swift.Bool", "Swift.Int32" }, false)]
    [InlineData(new[] { "Swift.String", "Swift.Int" }, false)]
    [InlineData(new[] { "Swift.Optional", "Swift.Int" }, false)]
    public void OnlyIntegerTuplesOfAtMostTwoWords_HaveACarrier(string[] elements, bool carried)
    {
        var handler = new TupleHandler(new TypeDatabase());
        var tuple = new TupleTypeSpec(elements.Select(e => (TypeSpec)new NamedTypeSpec(e)).ToList());

        var fields = handler.GetDirectCarrierFieldTypes(tuple);

        Assert.Equal(carried, fields is not null);
        if (fields is not null)
            Assert.Equal(elements.Length, fields.Count);
    }

    [Fact]
    public void WithResultTupleCarrier_DeclaresTheImportWithItsCarrier_AndLeavesTheTupleOnTheSignature()
    {
        var signature = new Signature("ValueTuple<long, int>", new[] { new Parameter(MarshalledType.SwiftSelfUntypedType.Instance, "self") })
        {
            ResultTupleCarrier = new DirectTupleCarrier(new[] { "long", "int" }),
        };

        var (returnType, carriers) = signature.WithResultTupleCarrier("PInvoke_widened_1A2B");

        Assert.Equal("PInvoke_widened_1A2B_ResultTuple", returnType);
        Assert.Contains("internal struct PInvoke_widened_1A2B_ResultTuple", Assert.Single(carriers));
        Assert.Equal("ValueTuple<long, int>", signature.ReturnType);
    }

    [Fact]
    public void WithoutACarrier_TheImportIsDeclaredAsBefore()
    {
        var signature = new Signature("nint", new[] { new Parameter(new MarshalledType.Simple("int"), "value") });

        var (returnType, carriers) = signature.WithResultTupleCarrier("PInvoke_f");

        Assert.Equal("nint", returnType);
        Assert.Empty(carriers);
    }

    [Fact]
    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Test-only dynamically compiled fixture, retained in full.")]
    [UnconditionalSuppressMessage("Trimming", "IL2075", Justification = "Test-only dynamically compiled fixture, retained in full.")]
    public void Carrier_IsSequentialBlittable_ConvertsToTheTuple_AndIsReturnedAcrossATransition()
    {
        var carrier = new DirectTupleCarrier(new[] { "int", "long" });
        var source = $$"""
            using System.Runtime.CompilerServices;
            using System.Runtime.InteropServices;
            public static unsafe class Host
            {
                {{carrier.Declaration("Pair")}}

                [UnmanagedCallersOnly]
                private static Pair Swap(int first, long second) => new() { Item1 = checked((int)second), Item2 = first };

                public static (int, long) Call(int first, long second)
                {
                    delegate* unmanaged<int, long, Pair> swap = &Swap;
                    var result = swap(first, second);
                    return result;
                }

                public static int Size => Unsafe.SizeOf<Pair>();
            }
            """;

        var assembly = Compile(source);
        var host = assembly.GetType("Host")!;
        var pair = host.GetNestedType("Pair", BindingFlags.NonPublic)!;

        Assert.True(pair.IsLayoutSequential);
        Assert.Equal(16, (int)host.GetProperty("Size")!.GetValue(null)!);
        Assert.Equal(new[] { "Item1", "Item2" }, pair.GetFields().Select(f => f.Name));
        var swapped = ((int, long))host.GetMethod("Call")!.Invoke(null, new object[] { 7, 9L })!;
        Assert.Equal((9, 7L), swapped);
    }

    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Test-only dynamically compiled fixture, retained in full.")]
    private static Assembly Compile(string source)
    {
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator).Select(p => MetadataReference.CreateFromFile(p));
        var compilation = CSharpCompilation.Create("DirectTupleCarrier" + Guid.NewGuid().ToString("N"),
            new[] { CSharpSyntaxTree.ParseText(source) }, references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true));
        using var stream = new MemoryStream();
        var emitted = compilation.Emit(stream);
        Assert.True(emitted.Success, string.Join("\n", emitted.Diagnostics));
        return Assembly.Load(stream.ToArray());
    }
}
