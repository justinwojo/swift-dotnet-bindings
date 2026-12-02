// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System.Collections.Generic;
using System.Linq;

namespace BindingsGeneration;

/// <summary>
/// Writes the explicit interface implementations that let a conforming type satisfy protocol method
/// requirements whose Swift witnesses it emits under a different public C# name.
/// </summary>
/// <remarks>
/// <para>The protocol's interface and the conforming type name their members on separate paths. The
/// interface carries the protocol's resolved names (its own overload disambiguation, which can fold a
/// whole overload family onto label-derived names); the type carries its own (a method renamed for a
/// colliding property or for sharing its type's name, a sibling overload's disambiguation, and no
/// <c>Async</c> suffix when a synchronous method witnesses an async requirement). Neither name is
/// bent toward the other: renaming the type's member would move its public surface, and renaming the
/// interface's would break every other conformer. Instead the type implements the interface member
/// explicitly under the interface's name and forwards to its public method, so a call through the
/// interface reaches the same Swift witness a call on the type does.</para>
/// <para>What to bridge is decided by <see cref="ProtocolConformanceValidator.GetRequirementBridges"/>,
/// which runs the same validation that kept the conformance, so a conformance kept on the strength of
/// a bridge always gets it. Only interfaces the type actually lists are bridged (an explicit
/// implementation of an interface not in the base list is CS0540).</para>
/// </remarks>
internal static class RequirementBridgeEmitter
{
    /// <summary>
    /// Writes the bridges for every protocol <paramref name="typeDecl"/> conforms to whose interface is
    /// in <paramref name="listedInterfaces"/>, including the requirements of the same-module protocols
    /// those inherit. Each C# member is written once, however many listed interfaces reach it.
    /// </summary>
    public static void Emit(CSharpWriter csWriter, TypeDecl typeDecl, IReadOnlyCollection<string> listedInterfaces,
        string typeNameWithGenerics, ProtocolConformanceValidator conformanceValidator, ITypeDatabase typeDatabase)
    {
        var moduleName = typeDecl.ModuleDecl?.Name;
        if (moduleName is null)
            return;

        IEnumerable<TypeConformance> conformances = typeDecl switch
        {
            ClassDecl classDecl => classDecl.Conformances,
            StructDecl structDecl => structDecl.Conformances,
            EnumDecl enumDecl => enumDecl.Conformances,
            _ => Enumerable.Empty<TypeConformance>()
        };

        var written = new HashSet<string>(System.StringComparer.Ordinal);
        foreach (var conformance in conformances)
        {
            var protocolDecl = conformanceValidator.FindProtocol(conformance.Protocol.ModuleQualifiedName);
            if (protocolDecl is null)
                continue;
            var listedName = ProtocolConformanceHelper.ListedInterfaceName(conformance, typeNameWithGenerics, moduleName, typeDatabase);
            if (!listedInterfaces.Contains(listedName))
                continue;

            foreach (var bridge in conformanceValidator.GetRequirementBridges(typeDecl, protocolDecl))
            {
                // This runs after the type's methods are emitted, so a bridge to the type's own method
                // forwards to the name the emission stamped on it. A witness of this type that the
                // emission dropped after the interface was listed (its name could not be placed) has no
                // C# member to forward to: the member is implemented as a throwing stub, as the
                // interface's default member does for any requirement without a C# witness, rather
                // than forwarded to a guessed name that could reach some other method.
                var witnessDropped = bridge.Witness is { } witness
                    && ReferenceEquals(witness.ParentDecl, typeDecl) && !witness.WasEmitted;
                if (written.Add(bridge.MemberKey))
                    Write(csWriter, bridge, witnessDropped);
            }
        }
    }

    internal const string OverloadNotWitnessMessage =
        "Swift satisfies this protocol requirement with a protocol-extension default, which is reachable only for a value the binding wraps.";

    internal const string DroppedWitnessMessage =
        "The Swift method that implements this protocol requirement has no C# member in this binding.";

    /// <summary>
    /// Writes one bridge: the explicit implementation, forwarding to the type's public method — or,
    /// when <paramref name="witnessDropped"/>, throwing <see cref="System.NotSupportedException"/>.
    /// </summary>
    internal static void Write(CSharpWriter csWriter, RequirementBridge bridge, bool witnessDropped = false)
    {
        const string task = "global::System.Threading.Tasks.Task";
        const string tokenName = "cancellationToken";

        var parameters = bridge.Parameters
            .Select((p, i) => $"{(p.IsRef ? "ref " : "")}{p.Type} p{i}")
            .ToList();
        var arguments = bridge.Parameters
            .Select((p, i) => $"{(p.IsRef ? "ref " : "")}p{i}")
            .ToList();
        var hasResult = bridge.ResultType != "void";
        var receiver = bridge.WitnessReceiver is { } declaringClass ? $"(({declaringClass})this)" : "this";

        csWriter.WriteLine();
        if (witnessDropped)
        {
            if (bridge.IsAsync)
                parameters.Add($"global::System.Threading.CancellationToken {tokenName}");
            var droppedReturnType = !bridge.IsAsync ? bridge.ResultType : hasResult ? $"{task}<{bridge.ResultType}>" : task;
            csWriter.WriteLine($"{droppedReturnType} {bridge.InterfaceTypeName}.{bridge.InterfaceMethodName}({string.Join(", ", parameters)})");
            csWriter.Indent++;
            csWriter.WriteLine($"=> throw new global::System.NotSupportedException(\"{DroppedWitnessMessage}\");");
            csWriter.Indent--;
            return;
        }
        if (bridge.SwiftWitnessProxy is { } proxyClassName)
        {
            // The type's same-named method is an overload Swift does not use for the requirement; the
            // requirement's own witness is reached through the existential.
            csWriter.WriteLine($"{bridge.ResultType} {bridge.InterfaceTypeName}.{bridge.InterfaceMethodName}({string.Join(", ", parameters)})");
            SwiftWitnessForwarding.WriteBody(csWriter, bridge.InterfaceTypeName, proxyClassName,
                $"{bridge.InterfaceMethodName}({string.Join(", ", arguments)})", hasResult, OverloadNotWitnessMessage);
            return;
        }
        if (!bridge.IsAsync)
        {
            csWriter.WriteLine($"{bridge.ResultType} {bridge.InterfaceTypeName}.{bridge.InterfaceMethodName}({string.Join(", ", parameters)})");
            csWriter.Indent++;
            csWriter.WriteLine($"=> {receiver}.{bridge.WitnessMethodName}({string.Join(", ", arguments)});");
            csWriter.Indent--;
            return;
        }

        var returnType = hasResult ? $"{task}<{bridge.ResultType}>" : task;
        parameters.Add($"global::System.Threading.CancellationToken {tokenName}");
        var signature = $"{returnType} {bridge.InterfaceTypeName}.{bridge.InterfaceMethodName}({string.Join(", ", parameters)})";

        if (!bridge.WitnessIsSynchronous)
        {
            arguments.Add(tokenName);
            csWriter.WriteLine(signature);
            csWriter.Indent++;
            csWriter.WriteLine($"=> {receiver}.{bridge.WitnessMethodName}({string.Join(", ", arguments)});");
            csWriter.Indent--;
            return;
        }

        // A synchronous witness for an async requirement: run it and hand back a completed task, with
        // a Swift error (surfaced as an exception) or a cancellation requested before the call
        // carried by the task, as an awaited async member reports them.
        var typeArgument = hasResult ? $"<{bridge.ResultType}>" : "";
        var call = $"{receiver}.{bridge.WitnessMethodName}({string.Join(", ", arguments)})";
        csWriter.WriteLine(signature);
        csWriter.WriteLine("{");
        csWriter.Indent++;
        csWriter.WriteLine($"if ({tokenName}.IsCancellationRequested)");
        csWriter.Indent++;
        csWriter.WriteLine($"return {task}.FromCanceled{typeArgument}({tokenName});");
        csWriter.Indent--;
        csWriter.WriteLine("try");
        csWriter.WriteLine("{");
        csWriter.Indent++;
        if (hasResult)
        {
            csWriter.WriteLine($"return {task}.FromResult{typeArgument}({call});");
        }
        else
        {
            csWriter.WriteLine($"{call};");
            csWriter.WriteLine($"return {task}.CompletedTask;");
        }
        csWriter.Indent--;
        csWriter.WriteLine("}");
        csWriter.WriteLine("catch (global::System.Exception exception)");
        csWriter.WriteLine("{");
        csWriter.Indent++;
        csWriter.WriteLine($"return {task}.FromException{typeArgument}(exception);");
        csWriter.Indent--;
        csWriter.WriteLine("}");
        csWriter.Indent--;
        csWriter.WriteLine("}");
    }
}
