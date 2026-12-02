// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// One carrier class cannot witness two requirements that share a name in different shapes (a
/// property and a same-named method, or one property name with two types). Unrelated protocols that
/// clash conform to separate carrier classes (<c>EveryProtocol</c>, <c>EveryProtocol2</c>, ...) and
/// both keep their reverse-dispatch proxies; protocols linked by refinement share a carrier, and a
/// protocol refining both sides of a clash is still dropped and reported.
/// </summary>
public class CarrierLaneTests
{
    private const string ModuleName = TestDecls.DefaultModule;

    private static ProtocolDecl Gauge() => TestDecls.Protocol("Gauge", TestDecls.Property("reading"));

    private static ProtocolDecl Probe() =>
        TestDecls.Protocol("Probe", TestDecls.Method("reading", returnType: new NamedTypeSpec("Swift.Int")));

    private static ProtocolDecl Refining(string name, params ProtocolDecl[] parents)
    {
        var p = TestDecls.Protocol(name, TestDecls.Method($"{char.ToLowerInvariant(name[0])}{name[1..]}Extra"));
        p.InheritedProtocols = parents.Select(x => new NamedTypeSpec($"{ModuleName}.{x.Name}")).ToList();
        return p;
    }

    private static Dictionary<ProtocolDecl, int> Assign(params ProtocolDecl[] protocols) =>
        ModuleHandler.AssignCarrierLanes(protocols, new List<ProtocolDecl>(), protocols, new TypeDatabase());

    [Fact]
    public void UnrelatedPropertyAndMethodOfOneName_GoToSeparateLanes()
    {
        var gauge = Gauge();
        var probe = Probe();

        var lanes = Assign(gauge, probe);

        Assert.Equal(0, lanes[gauge]);
        Assert.Equal(1, lanes[probe]);
    }

    [Fact]
    public void RefiningProtocol_SharesItsParentsLane()
    {
        var gauge = Gauge();
        var probe = Probe();
        var scaled = Refining("ScaledProbe", probe);

        var lanes = Assign(gauge, probe, scaled);

        Assert.Equal(lanes[probe], lanes[scaled]);
        Assert.NotEqual(lanes[gauge], lanes[probe]);
    }

    [Fact]
    public void RefinementRecordedOnlyInTheGenericSignature_SharesItsParentsLane()
    {
        var gauge = Gauge();
        var probe = Probe();
        var scaled = TestDecls.Protocol("ScaledProbe", TestDecls.Method("scale"));
        scaled.GenericSignature = $"<Self : {ModuleName}.Probe>";

        var lanes = Assign(gauge, probe, scaled);

        Assert.Equal(lanes[probe], lanes[scaled]);
    }

    [Fact]
    public void AssociatedTypeConstraints_DoNotJoinTheirTargets()
    {
        // `protocol Holder { associatedtype A: Gauge; associatedtype B: Probe }` refines neither.
        var gauge = Gauge();
        var probe = Probe();
        var holder = TestDecls.Protocol("Holder", TestDecls.Method("hold"));
        holder.GenericSignature = $"<τ_0_0 where τ_0_0.A : {ModuleName}.Gauge, τ_0_0.B : {ModuleName}.Probe>";

        var lanes = ModuleHandler.AssignCarrierLanes(
            new List<ProtocolDecl> { gauge, probe }, new List<ProtocolDecl>(),
            new List<ProtocolDecl> { gauge, probe, holder }, new TypeDatabase());

        Assert.NotEqual(lanes[gauge], lanes[probe]);
    }

    [Fact]
    public void ParentOfAnotherModule_DoesNotJoinALocalNamesake()
    {
        // `protocol Error { func reading() -> Int }` beside `protocol Gauge: Swift.Error { var reading }`:
        // Gauge refines the standard library's Error, not the local one, so the two may split.
        var localError = TestDecls.Protocol("Error", TestDecls.Method("reading", returnType: new NamedTypeSpec("Swift.Int")));
        var gauge = Gauge();
        gauge.InheritedProtocols = new List<NamedTypeSpec> { new("Swift.Error") };

        var lanes = Assign(localError, gauge);

        Assert.NotEqual(lanes[localError], lanes[gauge]);
    }

    [Fact]
    public void OnePropertyNameWithTwoTypes_GoesToSeparateLanes()
    {
        var count = TestDecls.Protocol("Count", TestDecls.Property("value", new NamedTypeSpec("Swift.Int")));
        var label = TestDecls.Protocol("Label", TestDecls.Property("value", new NamedTypeSpec("Swift.String")));
        var same = TestDecls.Protocol("SameCount", TestDecls.Property("value", new NamedTypeSpec("Swift.Int")));

        var lanes = Assign(count, label, same);

        Assert.Equal(0, lanes[count]);
        Assert.Equal(1, lanes[label]);
        // The same name and type is one witness, shared on lane 0.
        Assert.Equal(0, lanes[same]);
    }

    [Fact]
    public void ModuleWithoutClashes_KeepsEveryProtocolOnLaneZero()
    {
        var a = TestDecls.Protocol("A", TestDecls.Property("a"));
        var b = TestDecls.Protocol("B", TestDecls.Method("b"));
        var c = TestDecls.Protocol("C", TestDecls.Property("a"));

        Assert.All(Assign(a, b, c).Values, lane => Assert.Equal(0, lane));
    }

    // Accepted limitation: protocols rooted in NSObjectProtocol conform through the Objective-C
    // carrier, which has no lanes, so a clash between two of them is still dropped and reported.
    [Fact]
    public void ObjCRootedClash_StaysOnTheSingleCarrier()
    {
        var gauge = Gauge();
        var probe = Probe();
        gauge.InheritedProtocols = new List<NamedTypeSpec> { new("ObjectiveC.NSObjectProtocol") };
        probe.InheritedProtocols = new List<NamedTypeSpec> { new("ObjectiveC.NSObjectProtocol") };

        var lanes = Assign(gauge, probe);

        Assert.Equal(0, lanes[gauge]);
        Assert.Equal(0, lanes[probe]);
    }

    [Fact]
    public void UnrelatedClash_EmitsBothConformancesAndBothProxies()
    {
        var (cs, swift, ctx) = EmitModule(Gauge(), Probe());

        Assert.Matches(@"extension EveryProtocol: (\w+\.)?Gauge\b", swift);
        Assert.Matches(@"public final class EveryProtocol2\b", swift);
        Assert.Matches(@"extension EveryProtocol2: (\w+\.)?Probe\b", swift);
        Assert.Contains("@_cdecl(\"SBW_CreateEveryProtocol2\")", swift);

        Assert.Contains("class GaugeProxy", cs);
        Assert.Contains("class ProbeProxy", cs);
        Assert.Contains("\"SBW_CreateEveryProtocol2\"", cs);
        Assert.DoesNotContain("ProbeProxy", ctx.SuppressedProxyClassNames);
        Assert.DoesNotContain("GaugeProxy", ctx.SuppressedProxyClassNames);
        Assert.Null(ctx.GetConformanceSkipReason($"{ModuleName}.Probe"));
    }

    [Fact]
    public void SecondCarrier_NamesItselfInItsTrapMessages()
    {
        var (_, swift, _) = EmitModule(Gauge(), Probe());

        var second = swift[swift.IndexOf("extension EveryProtocol2: ", StringComparison.Ordinal)..];
        second = second[..second.IndexOf("\n}\n", StringComparison.Ordinal)];
        Assert.Contains("[SwiftBindings] EveryProtocol2: ", second);
        Assert.DoesNotContain("[SwiftBindings] EveryProtocol: ", second);
    }

    /// <summary>
    /// Swift tells `CaseNamed` and `caseNamed` apart, but the vtable globals are named from the
    /// protocol with its first letter lowered, so both named one global and the wrapper failed to
    /// compile. Protocols that would share it keep their own casing instead.
    /// </summary>
    [Fact]
    public void ProtocolsDifferingOnlyByCase_GetTheirOwnVtableGlobals()
    {
        var upper = TestDecls.Protocol("CaseNamed", TestDecls.Method("upperValue", returnType: new NamedTypeSpec("Swift.Int")));
        var lower = TestDecls.Protocol("caseNamed", TestDecls.Method("lowerValue", returnType: new NamedTypeSpec("Swift.Int")));

        var (_, swift, _) = EmitModule(upper, lower);

        Assert.Contains("private var _CaseNamed_vtable = CaseNamed_vtable()", swift);
        Assert.Contains("private var _caseNamed_vtable = caseNamed_vtable()", swift);
        Assert.Matches(@"extension EveryProtocol\d*: (\w+\.)?CaseNamed\b", swift);
        Assert.Matches(@"extension EveryProtocol\d*: (\w+\.)?caseNamed\b", swift);
    }

    [Fact]
    public void ProtocolWithoutACaseOnlyTwin_KeepsTheLoweredVtableGlobal()
    {
        var (_, swift, _) = EmitModule(Gauge());

        Assert.Contains("private var _gauge_vtable = Gauge_vtable()", swift);
    }

    [Fact]
    public void ParentOfAnotherModule_KeepsTheConformanceOnItsOwnLane()
    {
        var localError = TestDecls.Protocol("Error", TestDecls.Method("reading", returnType: new NamedTypeSpec("Swift.Int")));
        var gauge = Gauge();
        gauge.InheritedProtocols = new List<NamedTypeSpec> { new("Swift.Error") };

        var (_, swift, ctx) = EmitModule(localError, gauge);

        Assert.Null(ctx.GetConformanceSkipReason($"{ModuleName}.Gauge"));
        Assert.Null(ctx.GetConformanceSkipReason($"{ModuleName}.Error"));
        Assert.Matches(@"extension EveryProtocol2?: (\w+\.)?Gauge\b", swift);
    }

    [Fact]
    public void ProtocolRefiningBothSides_StaysAGenuineConflict()
    {
        var gauge = Gauge();
        var probe = Probe();
        var both = Refining("GaugeProbe", gauge, probe);

        var (_, swift, ctx) = EmitModule(gauge, probe, both);

        // One component, one carrier: the method side is dropped and reported as before.
        Assert.DoesNotMatch(@"class EveryProtocol2\b", swift);
        Assert.Equal(EveryProtocolSkipCause.DroppedMemberKindConflict, ctx.GetConformanceSkipReason($"{ModuleName}.Probe"));
        Assert.Contains("ProbeProxy", ctx.SuppressedProxyClassNames);
        Assert.Matches(@"extension EveryProtocol: (\w+\.)?Gauge\b", swift);
    }

    private static (string cs, string swift, ModuleEmissionContext ctx) EmitModule(params ProtocolDecl[] protocols)
    {
        var moduleDecl = new ModuleDecl
        {
            Name = ModuleName,
            Dependencies = new List<string>(),
            Types = new List<TypeDecl>(protocols),
            Methods = new List<MethodDecl>(),
            Properties = new List<PropertyDecl>(),
            Protocols = new List<ProtocolDecl>(protocols),
            ParentDecl = null,
            ModuleDecl = null
        };
        foreach (var p in protocols)
            p.ModuleDecl = moduleDecl;

        var typeDatabase = new TypeDatabase();
        var swiftModule = new ModuleTypeDatabase("Swift", "/usr/lib/swift/libswiftCore.dylib");
        swiftModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("Swift.Int"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.NIntType,
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Swift.Int"),
                MetadataAccessor = "$sSiMa",
                Flags = TypeRecordFlags.Frozen,
                Kind = TypeRecordKind.Struct
            });
        typeDatabase.AddModuleDatabase(swiftModule);
        typeDatabase.AddModuleDatabase(new ModuleTypeDatabase(ModuleName, "/fake/path"));

        var csStringWriter = new StringWriter();
        var swiftStringWriter = new StringWriter();
        var handler = new ModuleHandler(new NullLogger<ModuleHandler>());
        var env = handler.Marshal(moduleDecl, typeDatabase);
        var emissionCtx = new ModuleEmissionContext();
        var context = new TypeHandlerContext(null, new(), null, EmissionContext: emissionCtx);
        handler.Emit(new CSharpWriter(csStringWriter), new SwiftWriter(swiftStringWriter), env,
            new Conductor(new NullLoggerFactory()), context);
        return (csStringWriter.ToString(), swiftStringWriter.ToString(), emissionCtx);
    }
}
