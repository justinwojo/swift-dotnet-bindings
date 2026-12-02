// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using System.Collections.Generic;
using System.IO;
using System.Linq;
using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// Unit coverage for <see cref="ClosedConstrainedClosureEmitter.IsEligible"/>, the GTC-gate
/// rescue predicate. The runtime behaviour (callbacks fire with the right values) is exercised
/// end-to-end by BindingTests <c>ClosedConstrainedClosureTests</c>; these tests pin the
/// eligibility <em>boundary</em> — the shapes the gate must REJECT so it can never route a
/// member to <c>RoutedElsewhere</c> that the emitter would then silently drop. Because
/// <c>IsEligible</c> and the emitter share <c>TryBuildPlan</c>, a rejection here is a guarantee
/// the emitter also declines that shape.
/// </summary>
public class ClosedConstrainedClosureEmitterTests
{
    // ─── Positive: the canonical closed-instantiation shape ────────────

    [Fact]
    public void IsEligible_ConstrainedExtensionOnGenericClass_EscapingClosure_ReturnsTrue()
    {
        var (method, db) = BuildEligibleMethod();
        Assert.True(ClosedConstrainedClosureEmitter.IsEligible(method, db));
    }

    [Fact]
    public void Emit_AutoclosureParam_ForwardsTheAdaptersValue()
    {
        // loadPixels(scaleBy:onSuccess:onReady: @autoclosure @escaping () -> Void): the adapter is a
        // function value, which the autoclosure parameter does not take; the call passes
        // `_adapted_onReady()`, which Swift wraps back into the autoclosure.
        var (method, db) = BuildEligibleMethod(extraAutoclosure: "onReady");
        var swiftOutput = new StringWriter();

        ClosedConstrainedClosureEmitter.EmitClosedConstrainedClosures(
            new CSharpWriter(new StringWriter()), new SwiftWriter(swiftOutput),
            (TypeDecl)method.ParentDecl!, method.ModuleDecl!, db, new ModuleEmissionContext(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);

        var call = swiftOutput.ToString().Split('\n').Single(line => line.Contains("obj.loadPixels("));
        Assert.Contains("onSuccess: _adapted_onSuccess, onReady: _adapted_onReady())", call);
    }

    [Theory]
    [InlineData("obj")]
    [InlineData("self_")]
    public void Emit_ScalarNamedLikeTheReceiver_IsForwardedUnderItsOwnBinding(string scalarName)
    {
        // The wrapper rebuilds the receiver into `obj` from `self_`; a scalar spelled either must
        // reach the call as itself, not be shadowed by (or redeclare) the receiver binding.
        var (method, db) = BuildEligibleMethod(scalarName: scalarName);
        var swiftOutput = new StringWriter();

        ClosedConstrainedClosureEmitter.EmitClosedConstrainedClosures(
            new CSharpWriter(new StringWriter()), new SwiftWriter(swiftOutput),
            (TypeDecl)method.ParentDecl!, method.ModuleDecl!, db, new ModuleEmissionContext(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);

        var swift = swiftOutput.ToString();
        var call = swift.Split('\n').Single(line => line.Contains("obj.loadPixels("));
        var binding = System.Text.RegularExpressions.Regex.Match(call, $@"{scalarName}: ([A-Za-z_][A-Za-z0-9_]*)").Groups[1].Value;
        Assert.NotEqual("obj", binding);
        Assert.NotEqual("self_", binding);
        Assert.Contains($"_ {binding}: Swift.Int32", swift);
    }

    /// <summary>
    /// The extension reads <c>self</c>'s handle for the call, which is then its last use: <c>self</c>
    /// is held in the finally, past the call.
    /// </summary>
    [Fact]
    public void Emit_HoldsTheReceiverUntilTheCallReturns()
    {
        var (method, db) = BuildEligibleMethod();
        var csOutput = new StringWriter();

        ClosedConstrainedClosureEmitter.EmitClosedConstrainedClosures(
            new CSharpWriter(csOutput), new SwiftWriter(new StringWriter()),
            (TypeDecl)method.ParentDecl!, method.ModuleDecl!, db, new ModuleEmissionContext(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);

        var cs = csOutput.ToString();
        BorrowedOwnerAssert.HeldAfter(cs, "GetLiveHandle((global::Swift.Runtime.ISwiftObject)self)", "self");
        var hold = cs.IndexOf("GC.KeepAlive(self);", StringComparison.Ordinal);
        Assert.True(cs.LastIndexOf("finally", hold, StringComparison.Ordinal) > cs.IndexOf("GetLiveHandle(", StringComparison.Ordinal), cs);
    }

    [Theory]
    [InlineData("direct mode")] // There is no companion library to carry the wrapper.
    [InlineData("two generic slots")] // One closed class anchor binds only one parent generic slot.
    [InlineData("inout scalar")] // An inout scalar needs address and writeback handling.
    [InlineData("extra conformance")] // The anchor may fail the additional conformance requirement.
    [InlineData("protocol anchor")] // A protocol constraint supplies no concrete class anchor.
    [InlineData("no closure")] // The ordinary method route needs no closure adapter.
    [InlineData("async")] // An async method needs a continuation path this wrapper cannot provide.
    [InlineData("non-generic parent")] // There is no parent generic slot to close.
    public void IsEligible_RejectsShapesWithoutAnApplicableClosedWrapper(string shape)
    {
        var (method, db) = shape switch
        {
            "direct mode" => BuildEligibleMethod(xcframeworkMode: false),
            "two generic slots" => BuildEligibleMethod(parentGenericParams: new[] { "Base", "Other" }),
            "inout scalar" => BuildEligibleMethod(scalarInOut: true),
            "extra conformance" => BuildEligibleMethod(extraSlotConstraint: "TestModule.SomeProtocol"),
            "protocol anchor" => BuildEligibleMethod(anchorKind: TypeRecordKind.Protocol),
            "no closure" => BuildEligibleMethod(includeClosure: false),
            "async" => BuildEligibleMethod(),
            "non-generic parent" => BuildEligibleMethod(parentGenericParams: Array.Empty<string>()),
            _ => throw new ArgumentOutOfRangeException(nameof(shape))
        };
        method.IsAsync = shape == "async";

        Assert.False(ClosedConstrainedClosureEmitter.IsEligible(method, db));
    }

    // ─── Label-only overloads collapse to one C# extension: decline the later one ──

    [Fact]
    public void IsEligible_LabelOnlyOverloadPair_EarlierEmits_LaterDeclined()
    {
        // register(success:) and register(failure:) — same name, same (Int32)->Void closure type,
        // differing only by argument label — project to the SAME C# `Register(Action<int>)` extension.
        // Emitting both is CS0111, so the gate must admit the earlier and decline the later (which then
        // surfaces a visible GenericTypeCallback skip). Otherwise the later would silently vanish.
        var (first, second, db) = BuildLabelOnlyOverloadPair();
        Assert.True(ClosedConstrainedClosureEmitter.IsEligible(first, db), "earlier-declared overload emits");
        Assert.False(ClosedConstrainedClosureEmitter.IsEligible(second, db), "later colliding overload is declined");
    }

    [Fact]
    public void IsEligible_DistinctClosureShapeOverloads_BothEligible()
    {
        // Same name but distinct closure shapes ((Int32)->Void vs (Int32,Int32)->Void) → distinct C#
        // delegate types (Action<int> vs Action<int,int>) → distinct, legal C# overloads. Neither
        // collides, so both stay eligible.
        var (first, second, db) = BuildLabelOnlyOverloadPair(distinctSecondClosure: true);
        Assert.True(ClosedConstrainedClosureEmitter.IsEligible(first, db));
        Assert.True(ClosedConstrainedClosureEmitter.IsEligible(second, db));
    }

    // ─── Scaffolding ────────────────────────────────────────────────────

    /// <summary>
    /// Builds one generic class parent carrying two closure methods with the SAME name declared in
    /// order (first, then second), differing only by argument label. When <paramref name="distinctSecondClosure"/>
    /// is false both take a <c>(Int32) -&gt; Void</c> closure (they collide in C#); otherwise the second
    /// takes a <c>(Int32, Int32) -&gt; Void</c> closure (distinct C# delegate → no collision).
    /// </summary>
    private static (MethodDecl first, MethodDecl second, TypeDatabase db) BuildLabelOnlyOverloadPair(
        bool distinctSecondClosure = false)
    {
        var (first, db) = BuildEligibleMethod();
        first.Name = "register";
        var parent = (ClassDecl)first.ParentDecl!;
        var moduleDecl = first.ModuleDecl!;
        // Relabel the first's closure param label to `success`.
        first.CSSignature[first.CSSignature.Count - 1].Name = "success";

        var closureArgs = distinctSecondClosure
            ? new[] { (TypeSpec)new NamedTypeSpec("Swift.Int32"), new NamedTypeSpec("Swift.Int32") }
            : new[] { (TypeSpec)new NamedTypeSpec("Swift.Int32") };
        var closure = new ClosureTypeSpec(new TupleTypeSpec(closureArgs), TupleTypeSpec.Empty);
        closure.Attributes.Add(new TypeSpecAttribute("escaping"));

        var second = new MethodDecl
        {
            Name = "register",
            MangledName = "$s10TestModule11HostWrapperCA2A9PixelHostRczrlE8register_FAILURE",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                MakeArg(string.Empty, TupleTypeSpec.Empty, moduleDecl, isInOut: false),
                MakeArg("scaleBy", new NamedTypeSpec("Swift.Int32"), moduleDecl, isInOut: false),
                MakeArg("failure", closure, moduleDecl, isInOut: false),
            },
            GenericParameters = new List<GenericArgumentDecl>
            {
                new GenericArgumentDecl("Base", "Base", new List<GenericParameterConformance>
                {
                    new GenericParameterConformance(
                        new[] { "Base" },
                        SwiftTypeName.FromModuleQualifiedName("TestModule.PixelHost"),
                        ConformanceKind.Protocol)
                }, new List<GenericParameterConformance>())
            },
            ParentDecl = parent,
            ModuleDecl = moduleDecl,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false
        };
        parent.Methods.Add(second); // declared AFTER first
        return (first, second, db);
    }


    /// <summary>
    /// Builds the canonical eligible shape — a generic class <c>HostWrapper&lt;Base&gt;</c> with an
    /// instance method <c>loadPixels(scaleBy: Int32, onSuccess: @escaping (Int32) -&gt; Void)</c>
    /// whose <c>Base</c> slot is constrained to the concrete class <c>PixelHost</c> — and lets each
    /// knob mutate exactly one axis so a negative test isolates a single rejection reason.
    /// </summary>
    private static (MethodDecl method, TypeDatabase db) BuildEligibleMethod(
        bool xcframeworkMode = true,
        string[]? parentGenericParams = null,
        bool scalarInOut = false,
        bool includeClosure = true,
        string? extraSlotConstraint = null,
        TypeRecordKind anchorKind = TypeRecordKind.Class,
        string? extraAutoclosure = null,
        string scalarName = "scaleBy")
    {
        parentGenericParams ??= new[] { "Base" };

        var db = new TypeDatabase();
        if (xcframeworkMode)
            db.AsyncLibraryName = "libSwiftBindings";

        var swiftModule = new ModuleTypeDatabase("Swift", "/usr/lib/swift/libswiftCore.dylib");
        swiftModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("Swift.Int32"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("System", "Int32"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Swift.Int32"),
                MetadataAccessor = "$ss5Int32VMa",
                Flags = TypeRecordFlags.Frozen,
                Kind = TypeRecordKind.Struct
            });
        db.AddModuleDatabase(swiftModule);

        var testModule = new ModuleTypeDatabase("TestModule", "/tmp/TestModule.dylib");
        testModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("TestModule.PixelHost"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", "PixelHost"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.PixelHost"),
                MetadataAccessor = "$s10TestModule9PixelHostCMa",
                Flags = TypeRecordFlags.RequiresMemoryManagement,
                Kind = anchorKind
            });
        testModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("TestModule.HostWrapper"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", "HostWrapper"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.HostWrapper"),
                MetadataAccessor = "$s10TestModule11HostWrapperCMa",
                Flags = TypeRecordFlags.RequiresMemoryManagement,
                Kind = TypeRecordKind.Class
            });
        db.AddModuleDatabase(testModule);

        var moduleDecl = new ModuleDecl
        {
            Name = "TestModule",
            Properties = new List<PropertyDecl>(),
            Methods = new List<MethodDecl>(),
            Types = new List<TypeDecl>(),
            Dependencies = new List<string>(),
            Protocols = new List<ProtocolDecl>(),
            ParentDecl = null,
            ModuleDecl = null
        };

        var parent = new ClassDecl
        {
            Name = "HostWrapper",
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.HostWrapper"),
            MangledName = "$s10TestModule11HostWrapperCN",
            Properties = new List<PropertyDecl>(),
            Methods = new List<MethodDecl>(),
            Types = new List<TypeDecl>(),
            Operators = new List<OperatorDecl>(),
            Subscripts = new List<SubscriptDecl>(),
            GenericParameters = new List<GenericArgumentDecl>(),
            Conformances = new List<TypeConformance>(),
            ParentDecl = moduleDecl,
            ModuleDecl = moduleDecl
        };
        foreach (var tp in parentGenericParams)
            parent.GenericParameters.Add(
                new GenericArgumentDecl(tp, tp, new List<GenericParameterConformance>(), new List<GenericParameterConformance>()));
        moduleDecl.Types.Add(parent);

        // Constraint on the Base slot: `where Base: PixelHost` (+ optional extra constraint).
        var slotConformances = new List<GenericParameterConformance>
        {
            new GenericParameterConformance(
                new[] { "Base" },
                SwiftTypeName.FromModuleQualifiedName("TestModule.PixelHost"),
                ConformanceKind.Protocol)
        };
        if (extraSlotConstraint != null)
            slotConformances.Add(new GenericParameterConformance(
                new[] { "Base" },
                SwiftTypeName.FromModuleQualifiedName(extraSlotConstraint),
                ConformanceKind.Protocol));

        var args = new List<ArgumentDecl>
        {
            MakeArg(string.Empty, TupleTypeSpec.Empty, moduleDecl, isInOut: false),
            MakeArg(scalarName, new NamedTypeSpec("Swift.Int32"), moduleDecl, isInOut: scalarInOut),
        };
        if (includeClosure)
        {
            var closure = new ClosureTypeSpec(
                new TupleTypeSpec(new[] { (TypeSpec)new NamedTypeSpec("Swift.Int32") }),
                TupleTypeSpec.Empty);
            closure.Attributes.Add(new TypeSpecAttribute("escaping"));
            args.Add(MakeArg("onSuccess", closure, moduleDecl, isInOut: false));
        }
        if (extraAutoclosure != null)
        {
            var autoclosure = new ClosureTypeSpec(TupleTypeSpec.Empty, TupleTypeSpec.Empty);
            autoclosure.Attributes.Add(new TypeSpecAttribute("autoclosure"));
            autoclosure.Attributes.Add(new TypeSpecAttribute("escaping"));
            args.Add(MakeArg(extraAutoclosure, autoclosure, moduleDecl, isInOut: false));
        }

        var method = new MethodDecl
        {
            Name = "loadPixels",
            MangledName = "$s10TestModule11HostWrapperCA2A9PixelHostRczrlE10loadPixels",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = args,
            GenericParameters = new List<GenericArgumentDecl>
            {
                new GenericArgumentDecl("Base", "Base", slotConformances, new List<GenericParameterConformance>())
            },
            ParentDecl = parent,
            ModuleDecl = moduleDecl,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false
        };
        parent.Methods.Add(method);

        return (method, db);
    }

    private static ArgumentDecl MakeArg(string name, TypeSpec typeSpec, ModuleDecl moduleDecl, bool isInOut)
    {
        return new ArgumentDecl
        {
            SwiftTypeSpec = typeSpec,
            Name = name,
            PrivateName = name,
            IsInOut = isInOut,
            IsGeneric = false,
            ParentDecl = null,
            ModuleDecl = moduleDecl
        };
    }
}
