// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System.Collections.Generic;
using System.IO;
using System.Linq;
using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// Tests for MarkerProtocolOverloadEmitter — typed overloads for an existential parameter whose
/// protocol has retroactive conformers, and the report rows for conformers with no typed route.
/// </summary>
[Collection("ReportCollector")]
public class MarkerProtocolOverloadEmitterTests
{
    #region EmitOverloads gates


    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EmitOverloads_AbsentConformers_NoOutput(bool hasEmptyMap)
    {
        var (csWriter, swiftWriter, output) = CreateWriters();
        var method = CreateBasicMethodDecl("doSomething");
        var map = hasEmptyMap ? new Dictionary<string, List<string>>() : null;

        MarkerProtocolOverloadEmitter.EmitOverloads(
            csWriter, swiftWriter, method, CreateMethodEnvironment(method), null, map);

        Assert.Empty(output.ToString());
    }

    [Fact]
    public void EmitOverloads_Constructor_Skipped()
    {
        var (csWriter, swiftWriter, output) = CreateWriters();
        var method = CreateBasicMethodDecl("init");
        method.IsConstructor = true;

        MarkerProtocolOverloadEmitter.EmitOverloads(
            csWriter, swiftWriter, method,
            CreateMethodEnvironment(method), null,
            new Dictionary<string, List<string>> { ["Proto"] = new() { "Swift.Int" } });

        Assert.Empty(output.ToString());
    }

    [Fact]
    public void EmitOverloads_AsyncMethod_Skipped()
    {
        var (csWriter, swiftWriter, output) = CreateWriters();
        var method = CreateBasicMethodDecl("doAsync");
        method.IsAsync = true;

        MarkerProtocolOverloadEmitter.EmitOverloads(
            csWriter, swiftWriter, method,
            CreateMethodEnvironment(method), null,
            new Dictionary<string, List<string>> { ["Proto"] = new() { "Swift.Int" } });

        Assert.Empty(output.ToString());
    }

    [Fact]
    public void EmitOverloads_ThrowingMethod_Skipped()
    {
        var (csWriter, swiftWriter, output) = CreateWriters();
        var method = CreateBasicMethodDecl("doThrow");
        method.Throws = true;

        MarkerProtocolOverloadEmitter.EmitOverloads(
            csWriter, swiftWriter, method,
            CreateMethodEnvironment(method), null,
            new Dictionary<string, List<string>> { ["Proto"] = new() { "Swift.Int" } });

        Assert.Empty(output.ToString());
    }

    [Fact]
    public void EmitOverloads_GenericParent_Skipped()
    {
        var (csWriter, swiftWriter, output) = CreateWriters();
        var method = CreateBasicMethodDecl("doWork");
        var parentDecl = CreateClassDecl("Container");
        parentDecl.GenericParameters.Add(new GenericArgumentDecl("τ_0_0", "Element", new(), new()));

        MarkerProtocolOverloadEmitter.EmitOverloads(
            csWriter, swiftWriter, method,
            CreateMethodEnvironment(method), parentDecl,
            new Dictionary<string, List<string>> { ["Proto"] = new() { "Swift.Int" } });

        Assert.Empty(output.ToString());
    }

    [Fact]
    public void EmitOverloads_NoMarkerProtocolParam_NoOutput()
    {
        var (csWriter, swiftWriter, output) = CreateWriters();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule();
        var method = new MethodDecl
        {
            Name = "doWork",
            MangledName = "$s10TestModule6doWorkyyF",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            Throws = false,
            IsAsync = false,
            CSSignature = new List<ArgumentDecl>
            {
                CreateArg("", TupleTypeSpec.Empty, moduleDecl),
                CreateArg("value", new NamedTypeSpec("Swift.Int"), moduleDecl)
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = CreateClassDecl("Widget"),
            ModuleDecl = moduleDecl,
            IsSynthesizedAccessor = false
        };

        MarkerProtocolOverloadEmitter.EmitOverloads(
            csWriter, swiftWriter, method,
            CreateMethodEnvironment(method), null,
            new Dictionary<string, List<string>> { ["OffsetTarget"] = new() { "Swift.Double" } });

        Assert.Empty(output.ToString());
    }

    [Fact]
    public void EmitOverloads_WithMarkerProtocolParam_EmitsOverload()
    {
        var (csWriter, swiftWriter, output) = CreateWriters();
        var swiftOutput = new StringWriter();
        var swWriter = new SwiftWriter(swiftOutput);

        var moduleDecl = EmitterTestHelpers.CreateEmptyModule();
        var parentDecl = CreateClassDecl("Widget");
        parentDecl.SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.Widget");

        var markerProtoSpec = new ProtocolListTypeSpec(new[] { new NamedTypeSpec("TestModule.OffsetTarget") });
        var method = new MethodDecl
        {
            Name = "offset",
            MangledName = "$s10TestModule6Widget6offsetyySiF",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            Throws = false,
            IsAsync = false,
            CSSignature = new List<ArgumentDecl>
            {
                CreateArg("", TupleTypeSpec.Empty, moduleDecl),
                CreateArg("amount", markerProtoSpec, moduleDecl)
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = parentDecl,
            ModuleDecl = moduleDecl,
            IsSynthesizedAccessor = false
        };

        var map = new Dictionary<string, List<string>>
        {
            ["OffsetTarget"] = new() { "Swift.Double", "Swift.Int" }
        };

        MarkerProtocolOverloadEmitter.EmitOverloads(
            csWriter, swWriter, method,
            CreateMethodEnvironment(method), parentDecl, map);

        var csResult = Flat(output.ToString());
        var swiftResult = swiftOutput.ToString();

        // Should emit C# overloads for double and nint
        Assert.Contains("public void Offset(double amount)", csResult);
        Assert.Contains("public void Offset(nint amount)", csResult);
        Assert.Contains("Typed overload taking Swift.Double", csResult);

        // Should emit P/Invoke declarations
        Assert.Contains("LibraryImport", csResult);

        // Should emit a Swift shim per conformer, under its own symbol
        Assert.Contains("@_silgen_name(\"MPW_Widget_offset_", swiftResult);
        Assert.Contains("_ amount: Swift.Double", swiftResult);
        Assert.Contains("_ amount: Swift.Int)", swiftResult);
    }

    [Fact]
    public void EmitOverloads_DescribesEachConformerShim()
    {
        var csOutput = new StringWriter();
        var swiftOutput = new StringWriter();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule();
        var parentDecl = CreateClassDecl("Widget");
        var method = new MethodDecl
        {
            Name = "offset",
            MangledName = "$s10TestModule6Widget6offsetyySiF",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            Throws = false,
            IsAsync = false,
            CSSignature = new List<ArgumentDecl>
            {
                CreateArg("", TupleTypeSpec.Empty, moduleDecl),
                CreateArg("amount", new ProtocolListTypeSpec(new[] { new NamedTypeSpec("TestModule.OffsetTarget") }), moduleDecl)
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = parentDecl,
            ModuleDecl = moduleDecl,
            IsSynthesizedAccessor = false
        };
        var ctx = new ModuleEmissionContext();
        var env = CreateMethodEnvironment(method);
        env.EmissionContext = ctx;

        MarkerProtocolOverloadEmitter.EmitOverloads(
            new CSharpWriter(csOutput), new SwiftWriter(swiftOutput), method, env, parentDecl,
            new Dictionary<string, List<string>> { ["OffsetTarget"] = new() { "Swift.Double", "Swift.Int" } });

        var swift = swiftOutput.ToString();
        var wrappers = SyntheticRegistration.AssertRegistered(ctx, swift, SwiftWrapperSynthesizer.MarkerProtocolOverload);
        // One wrapper per primitive conformer, each taking that conformer where the marker existential was.
        Assert.Equal(2, wrappers.Count);
        Assert.Contains(wrappers, w => w.Parameters.Any(p => p.SwiftType == "Swift.Double"));
        Assert.Contains(wrappers, w => w.Parameters.Any(p => p.SwiftType == "Swift.Int"));
        Assert.All(wrappers, w => Assert.Equal(method.MangledName, w.Forwards));
    }

    [Fact]
    public void EmitOverloads_RecordsEachOverloadAsTheConformerOverloadItIs()
    {
        // `Offset(double)` reaches `offset(amount:)` through its own wrapper. A newer SDK's
        // `offset(amount: Double)` declares that C# signature itself, so the Swift declaration record
        // must name the overload as one, or the package merge reads the moved signature as unchanged.
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule();
        var parentDecl = CreateClassDecl("Widget");
        var method = new MethodDecl
        {
            Name = "offset",
            MangledName = "$s10TestModule6Widget6offsetyySiF",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            Throws = false,
            IsAsync = false,
            CSSignature = new List<ArgumentDecl>
            {
                CreateArg("", TupleTypeSpec.Empty, moduleDecl),
                CreateArg("amount", new ProtocolListTypeSpec(new[] { new NamedTypeSpec("TestModule.OffsetTarget") }), moduleDecl)
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = parentDecl,
            ModuleDecl = moduleDecl,
            IsSynthesizedAccessor = false
        };
        var ctx = new ModuleEmissionContext();
        var env = CreateMethodEnvironment(method);
        env.EmissionContext = ctx;

        MarkerProtocolOverloadEmitter.EmitOverloads(
            new CSharpWriter(new StringWriter()), new SwiftWriter(new StringWriter()), method, env, parentDecl,
            new Dictionary<string, List<string>> { ["OffsetTarget"] = new() { "Swift.Double" } });

        var (key, swift) = Assert.Single(ctx.SwiftMemberDeclarations);
        Assert.StartsWith("Widget.Offset(", key);
        Assert.Equal(SwiftDeclarationMapEmitter.DescribeForwarder(SwiftDeclarationMapEmitter.Describe(method)!,
            "Swift.Double", SwiftDeclarationMapEmitter.MarkerConformerOverload), swift);
    }

    [Fact]
    public void EmitOverloads_ValueReturn_ReturnsThroughTheMembersMarshalling()
    {
        // A return other than void or the receiver marshals as the member's own return does.
        var (csWriter, swiftWriter, output) = CreateWriters();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule();

        var markerProtoSpec = new ProtocolListTypeSpec(new[] { new NamedTypeSpec("TestModule.OffsetTarget") });
        var method = new MethodDecl
        {
            Name = "offset",
            MangledName = "$s10TestModule6offsetyySiF",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            Throws = false,
            IsAsync = false,
            CSSignature = new List<ArgumentDecl>
            {
                CreateArg("", new NamedTypeSpec("Swift.Int"), moduleDecl),
                CreateArg("amount", markerProtoSpec, moduleDecl)
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = CreateClassDecl("Widget"),
            ModuleDecl = moduleDecl,
            IsSynthesizedAccessor = false
        };

        var map = new Dictionary<string, List<string>>
        {
            ["OffsetTarget"] = new() { "Swift.Double" }
        };

        MarkerProtocolOverloadEmitter.EmitOverloads(
            csWriter, swiftWriter, method,
            CreateMethodEnvironment(method), null, map);

        Assert.Contains("public nint Offset(double amount)", Flat(output.ToString()));
    }

    #endregion

    #region Parameters and returns

    [Fact]
    public void EmitOverloads_PassesEveryParameterThroughToItsWrapper()
    {
        // The wrapper declares every Swift parameter, so the P/Invoke and the C# overload must
        // carry every one too: a P/Invoke that stopped at the marker would leave the wrapper
        // reading the remaining arguments from whatever the registers held.
        var parent = CreateClassDecl("Widget");
        var method = CreateMarkerMethod("recordScaled", parent, TupleTypeSpec.Empty,
            CreateArg("scale", new NamedTypeSpec("Swift.Int32"), EmitterTestHelpers.CreateEmptyModule()));
        var (cs, swift) = Emit(method, parent, "Swift.Double");

        Assert.Contains("public void RecordScaled(double amount, int scale)", Flat(cs));
        Assert.Contains("_ amount: Swift.Double, _ scale: Swift.Int32", swift);
        Assert.Contains("scale: scale", swift);
        // The marker goes back in as the existential the method declares, so Swift cannot resolve
        // the call to a sibling overload the concrete value also fits.
        Assert.Contains("amount as any TestModule.OffsetTarget", swift);
        Assert.Contains("Swift.Double", swift);
        Assert.Contains("Swift.Int32", swift);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EmitOverloads_AnySpelledMarker_EmitsTheSameOverloads(bool inOut)
    {
        // The parser spells a single `any P` as a named type marked `any`, not as a one-protocol
        // list, so detection must accept both spellings. An inout marker is a different shape and
        // stays declined.
        var parent = CreateClassDecl("Widget");
        var method = CreateMarkerMethod("offset", parent, TupleTypeSpec.Empty);
        method.CSSignature[1] = CreateArg("amount", new NamedTypeSpec("TestModule.OffsetTarget") { IsAny = true }, EmitterTestHelpers.CreateEmptyModule());
        method.CSSignature[1].IsInOut = inOut;
        var (cs, _) = Emit(method, parent, "Swift.Double", "Swift.Int");

        if (inOut)
        {
            Assert.DoesNotContain("public void Offset(", cs);
            return;
        }
        Assert.Contains("public void Offset(double amount)", Flat(cs));
        Assert.Contains("public void Offset(nint amount)", Flat(cs));
    }

    [Theory]
    [InlineData("Swift.UInt16", "ushort")]
    [InlineData("Swift.Int8", "sbyte")]
    [InlineData("Swift.UInt64", "ulong")]
    public void EmitOverloads_EveryScalarPassesThrough(string swiftType, string csType)
    {
        var parent = CreateClassDecl("Widget");
        var method = CreateMarkerMethod("recordScaled", parent, TupleTypeSpec.Empty,
            CreateArg("scale", new NamedTypeSpec(swiftType), EmitterTestHelpers.CreateEmptyModule()));
        var (cs, _) = Emit(method, parent, "Swift.Double");

        Assert.Contains($"public void RecordScaled(double amount, {csType} scale)", Flat(cs));
    }

    [Fact]
    public void EmitOverloads_BoolPassThroughMarshalsAsOneByte()
    {
        var parent = CreateClassDecl("Widget");
        var method = CreateMarkerMethod("recordFlagged", parent, TupleTypeSpec.Empty,
            CreateArg("flag", new NamedTypeSpec("Swift.Bool"), EmitterTestHelpers.CreateEmptyModule()));
        var (cs, _) = Emit(method, parent, "Swift.Double");

        Assert.Contains("public void RecordFlagged(double amount, bool flag)", Flat(cs));
        Assert.Contains("UnmanagedType.U1)] bool flag", Flat(cs));
    }

    [Fact]
    public void EmitOverloads_NonScalarOtherParameter_MarshalsAsTheMembersOwn()
    {
        // The other parameters cross as the member's own do: a String is marshalled, not declined.
        var parent = CreateClassDecl("Widget");
        var method = CreateMarkerMethod("recordNamed", parent, TupleTypeSpec.Empty,
            CreateArg("name", new NamedTypeSpec("Swift.String"), EmitterTestHelpers.CreateEmptyModule()));
        var (cs, swift) = Emit(method, parent, "Swift.Double");

        Assert.Contains("public void RecordNamed(double amount, string name)", Flat(cs));
        Assert.Contains("_ amount: Swift.Double, _ name: Swift.String", swift);
    }

    [Fact]
    public void EmitOverloads_SelfReturn_AdoptsTheReturnedReference()
    {
        var parent = CreateClassDecl("Widget");
        var method = CreateMarkerMethod("adding", parent, new NamedTypeSpec("TestModule.Widget"));
        var (cs, _) = Emit(method, parent, "Swift.Double");

        Assert.Contains("public TestModule.Widget Adding(double amount)", Flat(cs));
        Assert.Contains("MarshalFromSwiftObject<TestModule.Widget>(", cs);
    }

    /// <summary>
    /// An instance overload reads its receiver off the payload handle, which is held until the call
    /// has returned, whether the overload returns.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EmitOverloads_InstanceOverload_HoldsTheReceiverUntilTheCallReturns(bool selfReturn)
    {
        var parent = CreateClassDecl("Widget");
        var method = CreateMarkerMethod(selfReturn ? "adding" : "offset", parent,
            selfReturn ? new NamedTypeSpec("TestModule.Widget") : TupleTypeSpec.Empty);
        var (cs, _) = Emit(method, parent, "Swift.Double");

        var addRef = cs.IndexOf("_handle.DangerousAddRef(", System.StringComparison.Ordinal);
        var call = cs.IndexOf("PInvoke_", addRef + 1, System.StringComparison.Ordinal);
        var release = cs.IndexOf("_handle.DangerousRelease()", call + 1, System.StringComparison.Ordinal);
        Assert.True(addRef >= 0 && call > addRef && release > call, cs);
    }

    [Fact]
    public void EmitOverloads_ReturnWithNoProjection_DeclinedWithARow()
    {
        // `BigWidget` has no C# projection, so no overload of the member can return it.
        var parent = CreateClassDecl("Widget");
        var method = CreateMarkerMethod("adding", parent, new NamedTypeSpec("TestModule.BigWidget"));
        ReportCollector.Reset();
        ReportCollector.Start(EmitterTestHelpers.CreateEmptyModule());
        try
        {
            var (cs, swift) = Emit(method, parent, "Swift.Double");
            var report = ReportCollector.Complete()!;

            Assert.Empty(cs);
            Assert.Empty(swift);
            Assert.Contains("Swift.Double", Assert.Single(report.SkippedItems).Details);
        }
        finally
        {
            ReportCollector.Reset();
        }
    }

    #endregion

    #region Typed routes for every conformer

    [Fact]
    public void EmitOverloads_StringAndObjCClassConformers_GetTypedOverloadsWithTheRestOfTheMember()
    {
        // Retroactive conformances on a stdlib struct and on an Objective-C class: neither C# type
        // implements the protocol's interface, so the typed overload is the only route that hands
        // Swift the conformer itself. The other parameter and the return marshal as the member's own.
        var parent = CreateClassDecl("Widget");
        var method = CreateMarkerMethod("describe", parent, new NamedTypeSpec("Swift.String"),
            CreateArg("label", new NamedTypeSpec("Swift.String"), EmitterTestHelpers.CreateEmptyModule()));
        var (cs, swift) = Emit(method, parent, "Swift.String", "Foundation.NumberFormatter", "Swift.Double");

        Assert.Contains("public string Describe(string amount, string label)", Flat(cs));
        Assert.Matches(@"public string Describe\((global::)?Foundation\.NSNumberFormatter amount, string label\)", Flat(cs));
        Assert.Contains("public string Describe(double amount, string label)", Flat(cs));
        // Each shim takes the conformer and passes it on as the existential the method declares.
        Assert.Contains("_ amount: Swift.String", swift);
        Assert.Matches(@"_ amount: (Foundation\.)?NumberFormatter", swift);
        Assert.Contains("amount as any TestModule.OffsetTarget", swift);
        Assert.Contains("label: label", swift);
    }

    [Fact]
    public void EmitOverloads_ThrowingMemberWithAReturn_GetsATypedOverload()
    {
        var parent = CreateClassDecl("Widget");
        var method = CreateMarkerMethod("measure", parent, new NamedTypeSpec("Swift.Int"));
        method.Throws = true;
        var (cs, swift) = Emit(method, parent, "Swift.Double");

        Assert.Contains("public nint Measure(double amount)", Flat(cs));
        Assert.Contains(" throws -> Swift.Int", swift);
        Assert.Contains("try self.measure(", swift);
    }

    [Fact]
    public void EmitOverloads_ConformerWithNoProjection_KeepsARowOfItsOwn()
    {
        var parent = CreateClassDecl("Widget");
        var method = CreateMarkerMethod("offset", parent, TupleTypeSpec.Empty);
        ReportCollector.Reset();
        ReportCollector.Start(EmitterTestHelpers.CreateEmptyModule());
        try
        {
            var (cs, _) = Emit(method, parent, "TestModule.Hidden", "Swift.Double");
            var report = ReportCollector.Complete()!;

            Assert.Contains("public void Offset(double amount)", Flat(cs));
            var row = Assert.Single(report.SkippedItems);
            Assert.Equal(SkipReason.UnsupportedExistential, row.Reason);
            Assert.Contains("TestModule.Hidden", row.Details);
            Assert.NotNull(row.DeclId);
            Assert.Equal("offset", row.Name);
        }
        finally
        {
            ReportCollector.Reset();
        }
    }

    /// <summary>
    /// A conformer the binding withdraws keeps a row and no overload: the type is known to the
    /// database, so the signature resolves, but the C# type is never declared.
    /// </summary>
    [Fact]
    public void EmitOverloads_WithdrawnConformer_KeepsARowAndNoOverload()
    {
        var parent = CreateClassDecl("Widget");
        var method = CreateMarkerMethod("offset", parent, TupleTypeSpec.Empty);
        ReportCollector.Reset();
        ReportCollector.Start(EmitterTestHelpers.CreateEmptyModule());
        try
        {
            ReportCollector.RecordTypeSkipped(CreateClassDecl("Banner"), SkipReason.UnsupportedType, "withdrawn");
            var (cs, swift) = Emit(method, parent, "TestModule.Banner", "Swift.Double");
            var report = ReportCollector.Complete()!;

            Assert.DoesNotContain("Banner", cs);
            Assert.DoesNotContain("Banner", swift);
            Assert.Contains("public void Offset(double amount)", Flat(cs));
            var row = Assert.Single(report.SkippedItems, r => r.Kind != BindingItemKind.Type);
            Assert.Equal(SkipReason.UnsupportedExistential, row.Reason);
            Assert.Contains("TestModule.Banner", row.Details);
        }
        finally
        {
            ReportCollector.Reset();
        }
    }

    /// <summary>
    /// A protocol the compiler treats as a marker (<c>Sendable</c>) has no witness table: the
    /// parameter projects as <c>object</c>, which boxes the caller's value as itself, so there is
    /// nothing for a typed overload to add and nothing lost to report.
    /// </summary>
    [Fact]
    public void EmitOverloads_CompilerMarkerProtocol_EmitsNothingAndRecordsNothing()
    {
        var parent = CreateClassDecl("Widget");
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule();
        var method = CreateMarkerMethod("accept", parent, TupleTypeSpec.Empty);
        method.CSSignature[1] = CreateArg("value", new ProtocolListTypeSpec(new[] { new NamedTypeSpec("Swift.Sendable") }), moduleDecl);
        ReportCollector.Reset();
        ReportCollector.Start(moduleDecl);
        try
        {
            var csOut = new StringWriter();
            var swiftOut = new StringWriter();
            var env = CreateMethodEnvironment(method);
            env.EmissionContext = new ModuleEmissionContext();
            MarkerProtocolOverloadEmitter.EmitOverloads(new CSharpWriter(csOut), new SwiftWriter(swiftOut), method, env, parent,
                new Dictionary<string, List<string>> { ["Sendable"] = new() { "TestModule.Widget", "Swift.Double" } });
            var report = ReportCollector.Complete()!;

            Assert.Empty(csOut.ToString());
            Assert.Empty(swiftOut.ToString());
            Assert.Empty(report.SkippedItems);
        }
        finally
        {
            ReportCollector.Reset();
        }
    }

    [Fact]
    public void EmitOverloads_AsyncMember_RecordsARowPerConformer()
    {
        var parent = CreateClassDecl("Widget");
        var method = CreateMarkerMethod("offset", parent, TupleTypeSpec.Empty);
        method.IsAsync = true;
        ReportCollector.Reset();
        ReportCollector.Start(EmitterTestHelpers.CreateEmptyModule());
        try
        {
            var (cs, swift) = Emit(method, parent, "Swift.Double", "Swift.Int");
            var report = ReportCollector.Complete()!;

            Assert.Empty(cs);
            Assert.Empty(swift);
            Assert.Equal(2, report.SkippedItems.Count);
            Assert.All(report.SkippedItems, r => Assert.Contains("async", r.Details));
            Assert.Equal(2, report.SkippedItems.Select(r => r.DeclId).Distinct().Count());
        }
        finally
        {
            ReportCollector.Reset();
        }
    }

    /// <summary>
    /// A variadic member cannot be called with its array forwarded as one argument; the shim calls
    /// it through the variadic function reference cast to its array form, as the ordinary wrapper
    /// does.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EmitOverloads_VariadicMember_ForwardsTheArrayThroughTheVariadicReference(bool throws)
    {
        var parent = CreateClassDecl("Widget");
        var method = CreateMarkerMethod("weigh", parent, new NamedTypeSpec("Swift.Int"),
            CreateArg("weights", new NamedTypeSpec("Swift.Array", new NamedTypeSpec("Swift.Int") { IsVariadic = true }), parent.ModuleDecl));
        method.HasVariadicParameter = true;
        method.Throws = throws;

        var (cs, swift) = Emit(method, parent, "Swift.Double");

        Assert.Contains("public nint Weigh(double amount, ", Flat(cs));
        var call = Assert.Single(swift.Split('\n'), l => l.Contains("self.weigh"));
        Assert.Contains("Swift.unsafeBitCast(self.weigh as (any TestModule.OffsetTarget, Swift.Int...)", call);
        Assert.Contains("[Swift.Int]", call);
        Assert.Contains(throws ? ") throws -> Swift.Int" : ") -> Swift.Int", call);
        Assert.Equal(throws, call.TrimStart().StartsWith("try ", System.StringComparison.Ordinal)
            || call.Contains("return try "));
    }

    /// <summary>
    /// Swift cannot reference a <c>mutating</c> method as a function value, so a mutating variadic
    /// member has no array form to forward through: each conformer keeps a row instead of an
    /// overload whose shim cannot build.
    /// </summary>
    [Fact]
    public void EmitOverloads_MutatingVariadicMember_KeepsARowPerConformer()
    {
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule();
        var parent = new StructDecl
        {
            Name = "Tally",
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.Tally"),
            MangledName = "$s10TestModule5TallyVN",
            IsFrozen = false,
            MetadataAccessor = "$s10TestModule5TallyVMa",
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
        var method = CreateMarkerMethod("add", parent, TupleTypeSpec.Empty,
            CreateArg("counts", new NamedTypeSpec("Swift.Array", new NamedTypeSpec("Swift.Int") { IsVariadic = true }), moduleDecl));
        method.HasVariadicParameter = true;
        method.IsMutating = true;
        ReportCollector.Reset();
        ReportCollector.Start(EmitterTestHelpers.CreateEmptyModule());
        try
        {
            var (cs, swift) = Emit(method, parent, "Swift.Double", "Swift.Int");
            var report = ReportCollector.Complete()!;

            Assert.DoesNotContain("unsafeBitCast", swift);
            Assert.DoesNotContain("Add(", cs);
            Assert.Equal(2, report.SkippedItems.Count(i => i.Details?.Contains("mutating") == true));
        }
        finally
        {
            ReportCollector.Reset();
        }
    }

    /// <summary>
    /// A conformer whose C# signature another member already declares has no typed route of its
    /// own: <c>Offset(nint)</c> calls the sibling <c>offset(amount: Int)</c>, a different Swift
    /// declaration, so the conformer keeps a row.
    /// </summary>
    [Fact]
    public void EmitOverloads_SignatureHeldBySibling_KeepsARowForThatConformer()
    {
        var parent = CreateClassDecl("Widget");
        var method = CreateMarkerMethod("offset", parent, TupleTypeSpec.Empty);
        var sibling = new MethodDecl
        {
            Name = "offset",
            MangledName = "$s10TestModule6WidgetC6offset6amountySi_tF",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            Throws = false,
            IsAsync = false,
            CSSignature = new List<ArgumentDecl>
            {
                CreateArg("", TupleTypeSpec.Empty, parent.ModuleDecl),
                CreateArg("amount", new NamedTypeSpec("Swift.Int"), parent.ModuleDecl),
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = parent,
            ModuleDecl = parent.ModuleDecl,
            IsSynthesizedAccessor = false
        };
        parent.Methods.Add(sibling);
        parent.Methods.Add(method);
        ReportCollector.Reset();
        ReportCollector.Start(EmitterTestHelpers.CreateEmptyModule());
        try
        {
            var (cs, _) = Emit(method, parent, "Swift.Double", "Swift.Int");
            var report = ReportCollector.Complete()!;

            Assert.Contains("public void Offset(double amount)", Flat(cs));
            Assert.DoesNotContain("public void Offset(nint amount)", Flat(cs));
            var row = Assert.Single(report.SkippedItems);
            Assert.Contains("Swift.Int", row.Details);
            Assert.NotNull(row.DeclId);
        }
        finally
        {
            ReportCollector.Reset();
        }
    }

    /// <summary>
    /// A member a bridge handles never reaches the ordinary post-processing, yet each conformer
    /// still gets its typed overload or a row: here the required <c>[any Equatable]</c> refuses the
    /// member, and each conformer overload, which carries the same parameter, is refused with a row
    /// of its own.
    /// </summary>
    [Fact]
    public void MethodHandler_BridgeRefusedMember_KeepsARowPerConformer()
    {
        var parent = CreateClassDecl("Widget");
        var method = CreateMarkerMethod("measure", parent, new NamedTypeSpec("Swift.Int"),
            CreateArg("filters", new NamedTypeSpec("Swift.Array",
                new ProtocolListTypeSpec(new[] { new NamedTypeSpec("Swift.Equatable") })), parent.ModuleDecl));
        foreach (var arg in method.CSSignature)
            arg.ParentDecl = method;
        parent.Methods.Add(method);
        ReportCollector.Reset();
        ReportCollector.Start(EmitterTestHelpers.CreateEmptyModule());
        try
        {
            var env = CreateMethodEnvironment(method);
            env.EmittedProjectedSignatures = new HashSet<string>();
            env.ReservedOverloadShapes = new Dictionary<string, int>();
            var context = TypeHandlerContext.Empty with
            {
                EmissionContext = new ModuleEmissionContext(),
                MarkerProtocolConformances = new Dictionary<string, List<string>>
                {
                    ["OffsetTarget"] = new() { "Swift.Double", "Swift.Int" },
                },
            };
            new MethodHandler(new Microsoft.Extensions.Logging.Abstractions.NullLogger<MethodHandler>()).Emit(
                new CSharpWriter(new StringWriter()), new SwiftWriter(new StringWriter()), env,
                new Conductor(new Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory()), context);
            var report = ReportCollector.Complete()!;

            var conformerRows = report.SkippedItems.Where(r => r.Details.Contains(" as TestModule.OffsetTarget")).ToList();
            Assert.Equal(2, conformerRows.Count);
            Assert.Contains(conformerRows, r => r.Details.Contains("Swift.Double"));
            Assert.Contains(conformerRows, r => r.Details.Contains("Swift.Int"));
            Assert.Equal(2, conformerRows.Select(r => r.DeclId).Distinct().Count());
        }
        finally
        {
            ReportCollector.Reset();
        }
    }

    #endregion

    #region Recovery units

    [Fact]
    public void EmitOverloads_EachOverloadOwnsItsOwnArtifacts()
    {
        var parent = CreateClassDecl("Widget");
        var method = CreateMarkerMethod("offset", parent, TupleTypeSpec.Empty);
        var csOut = new StringWriter();
        var swiftOut = new StringWriter();
        var csWriter = new CSharpWriter(csOut);
        var swiftWriter = new SwiftWriter(swiftOut);
        var env = CreateMethodEnvironment(method);
        env.EmissionContext = new ModuleEmissionContext();

        MarkerProtocolOverloadEmitter.EmitOverloads(csWriter, swiftWriter, method, env, parent,
            new Dictionary<string, List<string>> { ["OffsetTarget"] = new() { "Swift.Double", "Swift.Int" } });

        var cs = csOut.ToString();
        var swift = swiftOut.ToString();
        var csTiling = csWriter.Fragments.BuildTiling(cs.Length, FragmentOwners.ForDecl(method));
        var swiftTiling = swiftWriter.Fragments.BuildTiling(swift.Length, FragmentOwners.ForDeclWrapper(method));
        foreach (var (conformer, csType) in new[] { ("Swift.Double", "double"), ("Swift.Int", "nint") })
        {
            var id = MarkerProtocolOverloadEmitter.OverloadId(env.SourceDeclId, "TestModule.OffsetTarget", conformer);
            Assert.NotEqual(env.SourceDeclId, id);
            var shortName = conformer.Substring(conformer.LastIndexOf('.') + 1);
            // The overload's C# (P/Invoke and method) and its Swift shim and wrapper sit in its own fragments.
            Assert.Contains(csTiling, f => f.Owner.Artifact.Decl == id
                && Flat(cs.Substring(f.Start, f.End - f.Start)).Contains($"Offset({csType} amount)"));
            Assert.Contains(swiftTiling, f => f.Owner.Artifact.Decl == id
                && swift.Substring(f.Start, f.End - f.Start).Contains($"_{shortName}\")"));
            Assert.Contains(swiftTiling, f => f.Owner.Artifact.Decl == id
                && swift.Substring(f.Start, f.End - f.Start).Contains("@_cdecl("));
        }
        // Nothing of either overload is left on the method's own unit.
        Assert.DoesNotContain(csTiling, f => f.Owner.Artifact.Decl == env.SourceDeclId
            && cs.Substring(f.Start, f.End - f.Start).Contains("PInvoke_"));
        Assert.DoesNotContain(swiftTiling, f => f.Owner.Artifact.Decl == env.SourceDeclId
            && swift.Substring(f.Start, f.End - f.Start).Contains("MPW_"));
    }

    [Fact]
    public void EmitOverloads_DeniedOverload_LeavesATombstoneAndKeepsItsSiblings()
    {
        var parent = CreateClassDecl("Widget");
        var method = CreateMarkerMethod("offset", parent, TupleTypeSpec.Empty);
        var denied = MarkerProtocolOverloadEmitter.OverloadId(
            DeclIdFactory.ForMethod(method), "TestModule.OffsetTarget", "Swift.Double");
        using var attempt = EmissionAttempt.Begin(WrapperDenylistSeed.Build(
            new HashSet<RecoveryUnitId> { RecoveryUnitId.Create(denied, RecoveryScope.LeafApi) }));

        var (cs, swift) = Emit(method, parent, "Swift.Double", "Swift.Int");

        Assert.Contains("Unsupported:", cs);
        Assert.Contains("Swift.Double as TestModule.OffsetTarget", cs);
        Assert.DoesNotContain("double amount", Flat(cs));
        Assert.DoesNotContain("Swift.Double", swift);
        Assert.Contains("public void Offset(nint amount)", Flat(cs));
        Assert.Contains("_ amount: Swift.Int)", swift);
        Assert.False(attempt.Abandoned);
    }

    [Fact]
    public void TryEmitForWithdrawnMethod_RecoveryWithdrawal_ReplaysEveryOverload()
    {
        // The overloads call wrappers of their own, so withdrawing the method they convenience
        // must not take them with it.
        var parent = CreateClassDecl("Widget");
        var method = CreateMarkerMethod("offset", parent, TupleTypeSpec.Empty);
        using var attempt = EmissionAttempt.Begin(WrapperDenylistSeed.Build(new HashSet<RecoveryUnitId>
            { RecoveryUnitId.Create(DeclIdFactory.ForMethod(method), RecoveryScope.LeafApi) }));

        var (cs, swift) = Replay(method);

        Assert.Contains("public void Offset(double amount)", Flat(cs));
        Assert.Contains("public void Offset(nint amount)", Flat(cs));
        Assert.Contains("_ amount: Swift.Double)", swift);
        Assert.Contains("_ amount: Swift.Int)", swift);
    }

    [Fact]
    public void TryEmitForWithdrawnMethod_ReplaysUnderTheNameTheMethodsEmissionGaveThem()
    {
        // The overload resolver renamed the method (a sibling took the bare name), so its overloads
        // were emitted under the new name. Replayed under a recomputed bare name, they would collide
        // with the sibling's own overloads.
        var parent = CreateClassDecl("Widget");
        var method = CreateMarkerMethod("offset", parent, TupleTypeSpec.Empty);
        using var attempt = EmissionAttempt.Begin(WrapperDenylistSeed.Build(new HashSet<RecoveryUnitId>
            { RecoveryUnitId.Create(DeclIdFactory.ForMethod(method), RecoveryScope.LeafApi) }));

        var (cs, _) = Replay(method, disambiguatedName: "offsetSecond");

        Assert.Contains("public void OffsetSecond(double amount)", Flat(cs));
        Assert.DoesNotContain("public void Offset(", Flat(cs));
    }

    [Fact]
    public void TryEmitForWithdrawnMethod_NothingEmittedEarlier_ReplaysNothing()
    {
        var parent = CreateClassDecl("Widget");
        var method = CreateMarkerMethod("offset", parent, TupleTypeSpec.Empty);
        using var attempt = EmissionAttempt.Begin(WrapperDenylistSeed.Build(new HashSet<RecoveryUnitId>
            { RecoveryUnitId.Create(DeclIdFactory.ForMethod(method), RecoveryScope.LeafApi) }));

        var (cs, swift) = Replay(method, earlierAttemptEmitted: false);

        Assert.Empty(cs);
        Assert.Empty(swift);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TryEmitForWithdrawnMethod_NotARecoveryWithdrawal_EmitsNothing(bool emitterThrew)
    {
        // An emitter that threw on the method is not re-entered for it; a method nothing withdrew
        // already ran its overloads as post-processors.
        var parent = CreateClassDecl("Widget");
        var method = CreateMarkerMethod("offset", parent, TupleTypeSpec.Empty);
        var units = emitterThrew
            ? new HashSet<RecoveryUnitId> { RecoveryUnitId.Create(DeclIdFactory.ForMethod(method), RecoveryScope.LeafApi) }
            : new HashSet<RecoveryUnitId>();
        using var attempt = EmissionAttempt.Begin(WrapperDenylistSeed.Build(units, _ => EmitterFaultOrigin.EmitterException));

        var (cs, swift) = Replay(method);

        Assert.Empty(cs);
        Assert.Empty(swift);
    }

    /// <summary>
    /// Replays the method's overloads as the withdrawn-method loop does, after an earlier attempt
    /// (unless <paramref name="earlierAttemptEmitted"/> is false) emitted them under
    /// <paramref name="disambiguatedName"/> and the driver carried that attempt's recipes forward.
    /// </summary>
    private static (string Cs, string Swift) Replay(MethodDecl method, string disambiguatedName = null, bool earlierAttemptEmitted = true)
    {
        var conformances = new Dictionary<string, List<string>> { ["OffsetTarget"] = new() { "Swift.Double", "Swift.Int" } };
        var emissionContext = new ModuleEmissionContext();
        if (earlierAttemptEmitted)
        {
            var earlier = CreateMethodEnvironment(method);
            earlier.EmissionContext = emissionContext;
            earlier.DisambiguatedNameInput = disambiguatedName;
            MarkerProtocolOverloadEmitter.EmitOverloads(new CSharpWriter(new StringWriter()), new SwiftWriter(new StringWriter()),
                method, earlier, method.ParentDecl as TypeDecl, conformances);
            emissionContext.SeedDefaultOverloadRecipes(new Dictionary<DeclId, DefaultOverloadReplayRecipe>(emissionContext.CompletedDefaultOverloadRecipes));
        }

        var csOut = new StringWriter();
        var swiftOut = new StringWriter();
        var context = new TypeHandlerContext(null, new(), null,
            MarkerProtocolConformances: conformances, EmissionContext: emissionContext);
        MarkerProtocolOverloadEmitter.TryEmitForWithdrawnMethod(method, new CSharpWriter(csOut), new SwiftWriter(swiftOut),
            CreateTypeDatabase(), context, siblingPropertyNames: null, emittedProjectedSignatures: new(), reservedOverloadShapes: new());
        return (csOut.ToString(), swiftOut.ToString());
    }

    private static (string Cs, string Swift) Emit(MethodDecl method, TypeDecl parent, params string[] conformers)
    {
        var csOut = new StringWriter();
        var swiftOut = new StringWriter();
        var env = CreateMethodEnvironment(method);
        env.EmissionContext = new ModuleEmissionContext();
        MarkerProtocolOverloadEmitter.EmitOverloads(new CSharpWriter(csOut), new SwiftWriter(swiftOut), method, env, parent,
            new Dictionary<string, List<string>> { ["OffsetTarget"] = conformers.ToList() });
        return (csOut.ToString(), swiftOut.ToString());
    }

    private static MethodDecl CreateMarkerMethod(string name, TypeDecl parent, TypeSpec returnSpec, params ArgumentDecl[] extra)
    {
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule();
        var signature = new List<ArgumentDecl>
        {
            CreateArg("", returnSpec, moduleDecl),
            CreateArg("amount", new ProtocolListTypeSpec(new[] { new NamedTypeSpec("TestModule.OffsetTarget") }), moduleDecl),
        };
        signature.AddRange(extra);
        return new MethodDecl
        {
            Name = name,
            MangledName = $"$s10TestModule6WidgetC{name.Length}{name}yyAA12OffsetTarget_pF",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            Throws = false,
            IsAsync = false,
            CSSignature = signature,
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = parent,
            ModuleDecl = moduleDecl,
            IsSynthesizedAccessor = false
        };
    }

    #endregion

    #region Helpers

    /// <summary>
    /// The C# with runs of spaces collapsed and the member modifiers the class pipeline adds
    /// dropped, so a declaration reads as <c>public void Offset(double amount)</c>.
    /// </summary>
    private static string Flat(string cs)
    {
        var flat = System.Text.RegularExpressions.Regex.Replace(cs, "[ \t]+", " ");
        return flat.Replace("( ", "(").Replace("public virtual ", "public ");
    }

    private static (CSharpWriter csWriter, SwiftWriter swiftWriter, StringWriter output) CreateWriters()
    {
        var output = new StringWriter();
        var csWriter = new CSharpWriter(output);
        var swiftOutput = new StringWriter();
        var swiftWriter = new SwiftWriter(swiftOutput);
        return (csWriter, swiftWriter, output);
    }

    private static ClassDecl CreateClassDecl(string name)
    {
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule();
        return new ClassDecl
        {
            Name = name,
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"TestModule.{name}"),
            MangledName = $"$s10TestModule{name.Length}{name}CN",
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
    }

    private static MethodDecl CreateBasicMethodDecl(string name)
    {
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule();
        return new MethodDecl
        {
            Name = name,
            MangledName = $"$s10TestModule{name.Length}{name}yyF",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            Throws = false,
            IsAsync = false,
            CSSignature = new List<ArgumentDecl>
            {
                CreateArg("", TupleTypeSpec.Empty, moduleDecl)
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = CreateClassDecl("TestType"),
            ModuleDecl = moduleDecl,
            IsSynthesizedAccessor = false
        };
    }

    private static ArgumentDecl CreateArg(string name, TypeSpec typeSpec, ModuleDecl moduleDecl)
    {
        return new ArgumentDecl
        {
            Name = name,
            PrivateName = name,
            SwiftTypeSpec = typeSpec,
            IsInOut = false,
            IsGeneric = false,
            ParentDecl = null,
            ModuleDecl = moduleDecl
        };
    }

    [Fact]
    public void ConformersOf_NamesakeProtocol_KeepsOnlyItsOwnConformers()
    {
        // The harvest keys conformances by the protocol's last name, so a module's own `Sendable`
        // collects the standard library marker's conformers too.
        var db = new TypeDatabase();
        var module = new ModuleTypeDatabase("TestModule", "/tmp/TestModule.dylib");
        void Add(string name, params string[] conformances) => module.RegisterType(
            SwiftTypeName.FromModuleQualifiedName(name),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", name.Substring(name.IndexOf('.') + 1)),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName(name),
                MetadataAccessor = "",
                Flags = TypeRecordFlags.None,
                Kind = TypeRecordKind.Struct,
                ProtocolConformances = conformances.Select(SwiftTypeName.FromModuleQualifiedName).ToList(),
            });
        Add("TestModule.StdlibOnly", "Swift.Sendable", "Swift.Equatable");
        Add("TestModule.Own", "Dep.Sendable");
        Add("TestModule.Both", "Swift.Sendable", "Dep.Sendable");
        Add("TestModule.Unrelated", "Swift.Equatable");
        db.AddModuleDatabase(module);

        var harvested = new List<string> { "TestModule.StdlibOnly", "TestModule.Own", "TestModule.Both", "TestModule.Unrelated", "TestModule.Unknown" };
        var own = MarkerProtocolOverloadEmitter.ConformersOf("Dep.Sendable", harvested, db);

        Assert.Equal(new[] { "TestModule.Own", "TestModule.Both", "TestModule.Unrelated", "TestModule.Unknown" }, own);
    }

    private static readonly string s_dbDir = Path.Combine(System.AppDomain.CurrentDomain.BaseDirectory, "Swift");

    private static TypeDatabase CreateTypeDatabase()
    {
        var typeDatabase = new TypeDatabase();
        typeDatabase.LoadModuleDatabaseFromFile(Path.Combine(s_dbDir, "SwiftDatabase.xml")).GetAwaiter().GetResult();
        typeDatabase.LoadModuleDatabaseFromFile(Path.Combine(s_dbDir, "FoundationDatabase.xml")).GetAwaiter().GetResult();
        typeDatabase.AsyncLibraryName = "TestModuleSwiftBindings";

        var testModule = new ModuleTypeDatabase("TestModule", "/tmp/TestModule.dylib");
        testModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("TestModule.Widget"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", "Widget"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.Widget"),
                MetadataAccessor = "$s10TestModule6WidgetCMa",
                Flags = TypeRecordFlags.None,
                Kind = TypeRecordKind.Class,
            });
        testModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("TestModule.Tally"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", "Tally"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.Tally"),
                MetadataAccessor = "$s10TestModule5TallyVMa",
                Flags = TypeRecordFlags.RequiresMemoryManagement,
                Kind = TypeRecordKind.Struct,
            });
        // A type the database knows but this binding withdraws (a skipped kind).
        testModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("TestModule.Banner"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", "Banner"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.Banner"),
                MetadataAccessor = "$s10TestModule6BannerCMa",
                Flags = TypeRecordFlags.None,
                Kind = TypeRecordKind.Class,
            });
        typeDatabase.AddModuleDatabase(testModule);
        return typeDatabase;
    }

    private static MethodEnvironment CreateMethodEnvironment(MethodDecl method)
    {
        return new MethodEnvironment(method, CreateTypeDatabase());
    }

    #endregion
}
