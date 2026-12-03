// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using System.Collections.Generic;
using System.Linq;
using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// An <c>@autoclosure () -> T</c> parameter is lowered to an eager <c>T</c>: the C# member takes the
/// value and the wrapper hands it to Swift, which wraps it into the autoclosure at the call. These
/// tests pin which closures qualify and what the lowered declaration keeps of the original.
/// </summary>
public class AutoclosureLoweringTests
{
    private static ClosureTypeSpec Closure(TypeSpec returnType, bool autoclosure = true, bool isAsync = false)
    {
        var closure = new ClosureTypeSpec(TupleTypeSpec.Empty, returnType) { IsAsync = isAsync };
        if (autoclosure)
            closure.Attributes.Add(new TypeSpecAttribute("autoclosure"));
        return closure;
    }

    private static ArgumentDecl Arg(string name, TypeSpec type, bool hasDefault = false) => new()
    {
        SwiftTypeSpec = type,
        Name = name,
        PrivateName = name,
        IsInOut = false,
        IsGeneric = false,
        HasDefaultArg = hasDefault,
        ParentDecl = null,
        ModuleDecl = null,
    };

    private static MethodDecl Method(string name, string mangled, params ArgumentDecl[] args)
    {
        var method = new MethodDecl
        {
            Name = name,
            MangledName = mangled,
            MethodType = MethodType.Static,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl> { Arg(string.Empty, new NamedTypeSpec("Swift.String")) },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = null,
            ModuleDecl = null,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false,
        };
        method.CSSignature.AddRange(args);
        return method;
    }

    [Fact]
    public void IsLowerable_OnlySynchronousValueProducingAutoclosures()
    {
        Assert.True(AutoclosureLowering.IsLowerable(Closure(new NamedTypeSpec("Swift.Any"))));
        Assert.True(AutoclosureLowering.IsLowerable(Closure(new NamedTypeSpec("Swift.Int32"))));
        // An ordinary closure is a callback, not a deferred value.
        Assert.False(AutoclosureLowering.IsLowerable(Closure(new NamedTypeSpec("Swift.Any"), autoclosure: false)));
        // Filling an async autoclosure with a ready value would move its suspension point.
        Assert.False(AutoclosureLowering.IsLowerable(Closure(new NamedTypeSpec("Swift.Any"), isAsync: true)));
        // A Void autoclosure carries nothing to pass.
        Assert.False(AutoclosureLowering.IsLowerable(Closure(TupleTypeSpec.Empty)));
        Assert.False(AutoclosureLowering.IsLowerable(new NamedTypeSpec("Swift.Any")));
    }

    [Fact]
    public void BuildLoweredDecl_TakesTheResultTypeAndPlansAgainstTheDeclaration()
    {
        var any = new NamedTypeSpec("Swift.Any");
        var source = Method("info", "$s1M4infoyyypyXK_SitFZ",
            Arg("message", Closure(any)),
            Arg("context", new NamedTypeSpec("Swift.Int32"), hasDefault: true));

        var lowered = AutoclosureLowering.BuildLoweredDecl(source);

        Assert.NotSame(source, lowered);
        Assert.Equal(source.MangledName, lowered.MangledName);
        Assert.Equal(3, lowered.CSSignature.Count);
        Assert.Same(any, lowered.CSSignature[1].SwiftTypeSpec);
        Assert.Equal("Swift.Int32", lowered.CSSignature[2].SwiftTypeSpec.ToString());
        Assert.True(lowered.CSSignature[2].HasDefaultArg);
        Assert.All(lowered.CSSignature, arg => Assert.Same(lowered, arg.ParentDecl));

        // Routed through a Swift-source wrapper only, and the call plans against the declaration
        // with every parameter kept.
        Assert.True(lowered.IsGateReducedOverload);
        Assert.NotNull(lowered.GateReducedFrom);
        Assert.Same(source, lowered.GateReducedFrom!.Original);
        Assert.Equal(new[] { 0, 1 }, lowered.GateReducedFrom.KeptIndices);

        // The original is untouched: it still declares the autoclosure.
        Assert.IsType<ClosureTypeSpec>(source.CSSignature[1].SwiftTypeSpec);
    }

    [Fact]
    public void BuildLoweredDecl_AnOpaqueResult_IsAGenericParameter()
    {
        // `record(to region: @autoclosure () -> some P)`: the eager parameter is the method's
        // generic parameter, and must be marshalled as one. The closure itself is not generic, so the
        // flag is recomputed from the result rather than carried over.
        var source = Method("record", "$s1M6record2toyxyXK_tAA1PRzlF",
            Arg("region", Closure(new NamedTypeSpec("τ_0_0"))),
            Arg("tag", Closure(new NamedTypeSpec("Swift.Int32"))));

        var lowered = AutoclosureLowering.BuildLoweredDecl(source);

        Assert.True(lowered.CSSignature[1].IsGeneric);
        Assert.False(lowered.CSSignature[2].IsGeneric);
        Assert.False(source.CSSignature[1].IsGeneric);
    }

    [Fact]
    public void BuildLoweredDecl_OfATrailingDefaultReduction_KeepsTheReductionOrigin()
    {
        var source = Method("warn", "$s1M4warnyyypyXK_SStF",
            Arg("message", Closure(new NamedTypeSpec("Swift.Any"))),
            Arg("prefix", new NamedTypeSpec("Swift.String"), hasDefault: true));
        var reduced = DefaultParameterOverloadEmitter.BuildGateReducedDecl(source, 1);

        var lowered = AutoclosureLowering.BuildLoweredDecl(reduced);

        Assert.Equal(2, lowered.CSSignature.Count);
        Assert.Same(source, lowered.GateReducedFrom!.Original);
        Assert.Equal(new[] { 0 }, lowered.GateReducedFrom.KeptIndices);
    }

    [Fact]
    public void HasSameLabelledSibling_DeclinesWhenAValueOverloadTakesTheSameLabels()
    {
        // `log(_ value: Int32)` beside `log(_ message: @autoclosure () -> Any)`: once lowered, the
        // wrapper's `log(x)` could resolve to the value overload instead.
        var auto = Method("log", "$s1M3logyyypyXKF", Arg("_", Closure(new NamedTypeSpec("Swift.Any"))));
        var value = Method("log", "$s1M3logyys5Int32VF", Arg("_", new NamedTypeSpec("Swift.Int32")));
        var labelled = Method("log", "$s1M3log4lineys5Int32VF", Arg("line", new NamedTypeSpec("Swift.Int32")));

        Assert.True(AutoclosureLowering.HasSameLabelledSibling(auto, new[] { auto, value }));
        Assert.False(AutoclosureLowering.HasSameLabelledSibling(auto, new[] { auto, labelled }));
        Assert.False(AutoclosureLowering.HasSameLabelledSibling(auto, new[] { auto }));
    }
}
