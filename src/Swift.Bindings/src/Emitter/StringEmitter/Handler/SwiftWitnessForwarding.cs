// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

namespace BindingsGeneration;

/// <summary>
/// Reaches the Swift witness of a protocol requirement for a conformer the binding wraps, by boxing
/// the conformer as the protocol's existential and calling the member through the protocol's
/// Swift-backed proxy.
/// </summary>
/// <remarks>
/// <para>A requirement that Swift satisfies with a protocol-extension default has no member of its own
/// on a conformer that leans on that default, so the interface declares it as a default interface
/// member. A body that throws there fails every call through the interface on a value Swift
/// considers a perfectly good conformer. The existential is what Swift itself calls through: the
/// container carries the conformance's witness table, whose entry for the requirement is the default
/// (or whichever witness Swift chose), so the call lands exactly where a Swift caller's would.</para>
/// <para>Only a conformer the binding projects from Swift (a generated class, struct or enum, which
/// boxes itself through <c>IExistentialBoxable</c>) takes this path. A C# implementation of the
/// interface and a proxy have no Swift conformance to box, so they keep the throwing body. A proxy
/// member the proxy can only stub throws its own <c>NotSupportedException</c>, so no proxy decision
/// has to be known when this body is written.</para>
/// <para>The call is synchronous and the existential lives only for it: the proxy adopts the box when
/// the factory made a fresh one and releases it on <c>Dispose</c>, and borrows it otherwise.</para>
/// </remarks>
internal static class SwiftWitnessForwarding
{
    private const string Container = "global::Swift.Runtime.ExistentialContainer1";

    /// <summary>
    /// Whether the members of <paramref name="protocolDecl"/> can be forwarded: a non-generic protocol
    /// of this module whose existential is the opaque one-witness-table container and whose proxy
    /// class is emitted.
    /// </summary>
    public static bool CanForward(ProtocolDecl protocolDecl, ITypeDatabase typeDatabase, ModuleEmissionContext? ctx)
        => protocolDecl.ModuleDecl != null
            && !protocolDecl.IsClassBound
            && !protocolDecl.IsObjC
            && !protocolDecl.HasSelfRequirement
            && protocolDecl.AssociatedTypes.Count == 0
            && ProtocolProxyEmissionPolicy.Decide(protocolDecl, typeDatabase, ctx) == ProxyEmissionDecision.Emit;

    /// <summary>
    /// Whether a method requirement can be forwarded: an instance method that neither mutates (the
    /// mutation would land on the box, not on the C# value) nor suspends (the box outlives no call).
    /// </summary>
    public static bool CanForwardMethod(MethodDecl requirement)
        => !requirement.IsConstructor
            && requirement.MethodType != MethodType.Static
            && !requirement.IsMutating
            && !requirement.IsAsync;

    /// <summary>The proxy class name; it is emitted in the module's <c>SwiftInterop</c> namespace, which every generated file imports.</summary>
    public static string ProxyClassName(ProtocolDecl protocolDecl) => $"{protocolDecl.Name}Proxy";

    /// <summary>
    /// Writes a block body that runs <paramref name="memberAccess"/> (e.g. <c>Scale(p0)</c>, or a
    /// property name) on the conformer's Swift witness, and throws <paramref name="fallbackMessage"/>
    /// for any other implementation.
    /// </summary>
    /// <param name="interfaceName">The interface as the emitting scope spells it.</param>
    /// <param name="proxyClassName">The proxy class as the emitting scope spells it.</param>
    /// <param name="memberAccess">The member access to run on the interface-typed proxy.</param>
    /// <param name="hasResult">Whether the member returns a value.</param>
    public static void WriteBody(CSharpWriter writer, string interfaceName, string proxyClassName,
        string memberAccess, bool hasResult, string fallbackMessage)
    {
        writer.WriteLine("{");
        writer.Indent++;
        // Tested through `object`: written inside a C# struct (a frozen conformer's explicit bridge),
        // `this` has a static type the compiler resolves both tests against, and rejects them
        // (CS0183 for an always-true test, CS8121 for an interface the struct does not implement).
        writer.WriteLine($"if ((object)this is global::Swift.Runtime.IExistentialBoxable and not global::Swift.Runtime.ISwiftExistentialConvertible<{Container}>)");
        writer.WriteLine("{");
        writer.Indent++;
        writer.WriteLine($"var __sbWitness = new {proxyClassName}(global::Swift.Runtime.ExistentialContainerFactory.GetOrCreate<{interfaceName}>(this, out var __sbOwnsBox), __sbOwnsBox);");
        writer.WriteLine("try");
        writer.WriteLine("{");
        writer.Indent++;
        writer.WriteLine(hasResult
            ? $"return (({interfaceName})__sbWitness).{memberAccess};"
            : $"(({interfaceName})__sbWitness).{memberAccess};");
        if (!hasResult)
            writer.WriteLine("return;");
        writer.Indent--;
        writer.WriteLine("}");
        writer.WriteLine("finally");
        writer.WriteLine("{");
        writer.Indent++;
        writer.WriteLine("__sbWitness.Dispose();");
        writer.WriteLine("global::System.GC.KeepAlive(this);");
        writer.Indent--;
        writer.WriteLine("}");
        writer.Indent--;
        writer.WriteLine("}");
        writer.WriteLine($"throw new global::System.NotSupportedException(\"{fallbackMessage}\");");
        writer.Indent--;
        writer.WriteLine("}");
    }
}
