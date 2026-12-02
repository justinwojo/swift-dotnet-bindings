// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// A requirement Swift satisfies with a protocol-extension default is reached, for a conformer the
/// binding wraps, by boxing the conformer as the protocol's existential and calling the member
/// through the protocol's Swift-backed proxy. These pin which protocols and requirements qualify
/// and what the emitted body does.
/// </summary>
public class SwiftWitnessForwardingTests
{
    private static ProtocolDecl Protocol(out ModuleDecl module, out TypeDatabase db)
    {
        (module, db) = ConformanceRequirementBridgingTests.CreateModule("Scaling");
        return ConformanceRequirementBridgingTests.CreateProtocol("Scaling", module,
            ConformanceRequirementBridgingTests.CreateMethod("scale", module, ConformanceRequirementBridgingTests.Int, ("by", ConformanceRequirementBridgingTests.Int)));
    }

    [Fact]
    public void CanForward_PlainProtocolWithAnEmittedProxy()
    {
        var protocol = Protocol(out _, out var db);
        Assert.True(SwiftWitnessForwarding.CanForward(protocol, db, null));
        Assert.Equal("ScalingProxy", SwiftWitnessForwarding.ProxyClassName(protocol));
    }

    [Fact]
    public void CanForward_RefusesShapesWhoseExistentialIsNotTheOpaqueOneTableContainer()
    {
        var classBound = Protocol(out _, out var db);
        classBound.IsClassBound = true;
        Assert.False(SwiftWitnessForwarding.CanForward(classBound, db, null), "class-bound");

        var objc = Protocol(out _, out db);
        objc.IsObjC = true;
        Assert.False(SwiftWitnessForwarding.CanForward(objc, db, null), "@objc");

        var selfRequirement = Protocol(out _, out db);
        selfRequirement.HasSelfRequirement = true;
        Assert.False(SwiftWitnessForwarding.CanForward(selfRequirement, db, null), "Self requirement");
    }

    [Fact]
    public void CanForwardMethod_OnlyNonMutatingSynchronousInstanceMethods()
    {
        var (module, _) = ConformanceRequirementBridgingTests.CreateModule("Unused");
        MethodDecl Make() => ConformanceRequirementBridgingTests.CreateMethod("scale", module, ConformanceRequirementBridgingTests.Int);

        Assert.True(SwiftWitnessForwarding.CanForwardMethod(Make()));

        var mutating = Make();
        mutating.IsMutating = true;
        Assert.False(SwiftWitnessForwarding.CanForwardMethod(mutating), "a mutation would land on the box");

        var async = Make();
        async.IsAsync = true;
        Assert.False(SwiftWitnessForwarding.CanForwardMethod(async), "the box lives only for a synchronous call");

        var isStatic = Make();
        isStatic.MethodType = MethodType.Static;
        Assert.False(SwiftWitnessForwarding.CanForwardMethod(isStatic), "no instance to box");
    }

    [Fact]
    public void WriteBody_VoidMember_CallsThroughTheProxyAndKeepsTheFallback()
    {
        var output = new StringWriter();
        SwiftWitnessForwarding.WriteBody(new CSharpWriter(output), "IScaling", "ScalingProxy", "Reset(p0)", hasResult: false, "fallback");
        var text = output.ToString();

        Assert.Contains("((IScaling)__sbWitness).Reset(p0);", text);
        Assert.Contains("return;", text);
        Assert.DoesNotContain("return ((IScaling)", text);
        Assert.Contains("__sbWitness.Dispose();", text);
        Assert.Contains("global::System.GC.KeepAlive(this);", text);
        Assert.Contains("throw new global::System.NotSupportedException(\"fallback\");", text);
    }

    [Fact]
    public void WriteBody_CompilesInEveryScopeItIsWrittenIn()
    {
        // The body is written into an interface's default member and into a conformer's explicit
        // implementation, and a conformer can be a C# struct (a frozen Swift value type) or a class.
        // In a struct, a type test on `this` is resolved against the struct's static type: an
        // interface it implements is CS0183, one it does not is CS8121.
        string Body(string member, bool hasResult)
        {
            var output = new StringWriter();
            SwiftWitnessForwarding.WriteBody(new CSharpWriter(output), "global::Probe.IScaling", "global::Probe.ScalingProxy",
                member, hasResult, "fallback");
            return output.ToString();
        }

        var source = $$"""
            namespace Swift.Runtime
            {
                public interface IExistentialBoxable { }
                public interface ISwiftExistentialConvertible<T> { }
                public struct ExistentialContainer1 { }
                public static class ExistentialContainerFactory
                {
                    public static ExistentialContainer1 GetOrCreate<T>(T value, out bool ownsBox) { ownsBox = false; return default; }
                }
            }
            namespace Probe
            {
                public interface IScaling
                {
                    int Scale(int p0)
            {{Body("Scale(p0)", hasResult: true)}}
                    int Tally
                    {
                        get
            {{Body("Tally", hasResult: true)}}
                        set
            {{Body("Tally = value", hasResult: false)}}
                    }
                }
                public sealed class ScalingProxy : IScaling, System.IDisposable, Swift.Runtime.ISwiftExistentialConvertible<Swift.Runtime.ExistentialContainer1>
                {
                    public ScalingProxy(Swift.Runtime.ExistentialContainer1 container, bool owns) { }
                    public int Scale(int p0) => p0;
                    public int Tally { get => 0; set { } }
                    public void Dispose() { }
                }
                public struct FrozenScaler : IScaling, Swift.Runtime.IExistentialBoxable
                {
                    int IScaling.Scale(int p0)
            {{Body("Scale(p0)", hasResult: true)}}
                }
                public struct UnboxableScaler : IScaling
                {
                    int IScaling.Scale(int p0)
            {{Body("Scale(p0)", hasResult: true)}}
                }
                public sealed class SealedScaler : IScaling, Swift.Runtime.IExistentialBoxable
                {
                    int IScaling.Scale(int p0)
            {{Body("Scale(p0)", hasResult: true)}}
                }
            }
            """;
        var compilation = CSharpCompilation.Create("WitnessForwarding" + System.Guid.NewGuid().ToString("N"),
            new[] { CSharpSyntaxTree.ParseText(source) }, TestPlatformReferences.Host,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        using var stream = new MemoryStream();
        var emitted = compilation.Emit(stream);
        // CS0436: the stand-ins above shadow the referenced runtime's own types, deliberately (the
        // real IExistentialBoxable has members a stand-in conformer would have to implement).
        var problems = emitted.Diagnostics.Where(d => d.Severity >= DiagnosticSeverity.Warning && d.Id != "CS0436").ToList();
        Assert.True(emitted.Success && problems.Count == 0, string.Join("\n", problems) + "\n" + source);
    }
}
