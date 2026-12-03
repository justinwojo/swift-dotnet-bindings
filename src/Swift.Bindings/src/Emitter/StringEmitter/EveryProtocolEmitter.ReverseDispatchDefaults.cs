// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

namespace BindingsGeneration;

/// <summary>
/// Reverse dispatch of requirements Swift gives a protocol-extension default (see
/// <see cref="ReverseDispatchDefaults"/>). A C# type that leaves such a member to the interface's
/// default body cannot run Swift's default from C#, so the Swift witness asks C# first whether the
/// member is implemented, through a query function the C# proxy registers, and when it is not:
/// runs Swift's default through a forwarding type (<see cref="DefaultedRequirementVerdict.Boxed"/>),
/// or returns (<see cref="DefaultedRequirementVerdict.VoidNoOp"/>).
/// </summary>
public partial class EveryProtocolEmitter
{
    /// <summary>The defaults plan of the protocol whose conformance extension is being emitted.</summary>
    private ReverseDispatchDefaultsPlan? _currentDefaultsPlan;

    /// <summary>Ordinals whose witness consults the C# implementation query.</summary>
    private readonly SortedSet<int> _currentDefaultsHandled = new();

    /// <summary>Why the witness of an ordinal does not consult the query, where the plan does not say.</summary>
    private readonly Dictionary<int, string> _currentDefaultsUnhandledReasons = new();

    private const string SharedWitnessReason =
        "its Swift witness also serves a same-named requirement of another protocol, so it cannot ask this implementation";

    private void BeginDefaultsPlan(ProtocolDecl protocolDecl)
    {
        _currentDefaultsHandled.Clear();
        _currentDefaultsUnhandledReasons.Clear();
        _currentDefaultsPlan = ReverseDispatchDefaults.Build(
            protocolDecl, _typeDatabase, _emissionContext?.ExtensionDefaultsIndex);
    }

    /// <summary>
    /// Emits one forwarding type per <see cref="DefaultedRequirementVerdict.Boxed"/> requirement, at
    /// file scope ahead of the conformance extension. The type conforms to the protocol, holds the
    /// conformer as <c>any P</c>, forwards every instance requirement of the protocol and its
    /// module-local ancestors except the one it exists for, and leaves that one to the protocol's
    /// extension. Calling the requirement on it runs Swift's default with <c>self</c> = the
    /// forwarding type, so a default that reads another requirement reaches the conformer's own.
    /// </summary>
    private void EmitDefaultForwardingTypes(SwiftWriter writer, ProtocolDecl protocolDecl,
        IReadOnlyList<AvailabilityAnnotation>? protocolAvailability)
    {
        var plan = _currentDefaultsPlan;
        if (plan == null || plan.ForwardingTypeRefusal != null)
            return;
        var protocolName = protocolDecl.SwiftTypeName.ModuleQualifiedName;
        foreach (var requirement in plan.Boxed)
        {
            var typeName = ReverseDispatchDefaults.ForwardingTypeName(protocolDecl, requirement.Ordinal);
            writer.WriteLine($"// Runs {protocolDecl.Name}'s Swift default for '{MemberName(requirement.Member)}' when the C# implementation does not implement it.");
            OriginAnchorEmitter.Write(writer, FragmentOwners.ForDeclWrapper(protocolDecl).Artifact);
            WrapperEmitterHelpers.EmitSwiftAvailability(writer, protocolAvailability);
            var bases = plan.ForwardingTypeIsNSObject ? $"Foundation.NSObject, {protocolName}" : protocolName;
            writer.WriteLine($"fileprivate final class {typeName}: {bases} {{");
            writer.Indent++;
            // Nonisolated: a witness of a nonisolated requirement of a global-actor protocol builds it
            // synchronously, and the class takes the protocol's actor from its conformance. Each
            // witness call builds its own and reads the inner conformer only from that call.
            writer.WriteLine($"nonisolated(unsafe) var _sbInner: any {protocolName}");
            writer.WriteLine($"nonisolated init(_ inner: any {protocolName}) {{");
            writer.Indent++;
            writer.WriteLine("self._sbInner = inner");
            if (plan.ForwardingTypeIsNSObject)
                writer.WriteLine("super.init()");
            writer.Indent--;
            writer.WriteLine("}");

            foreach (var forwarded in plan.ForwardedProtocols)
            {
                foreach (var property in forwarded.Properties)
                {
                    if (ReferenceEquals(property, requirement.Member))
                        continue;
                    EmitForwardedProperty(writer, property, forwarded, protocolAvailability);
                }
                foreach (var method in forwarded.Methods)
                {
                    if (ReferenceEquals(method, requirement.Member))
                        continue;
                    EmitForwardedMethod(writer, method, forwarded, protocolAvailability);
                }
            }

            writer.Indent--;
            writer.WriteLine("}");
            writer.WriteLine();
        }
    }

    private void EmitForwardedProperty(SwiftWriter writer, PropertyDecl property, ProtocolDecl owner,
        IReadOnlyList<AvailabilityAnnotation>? protocolAvailability)
    {
        EmitForwardedMemberAvailability(writer, property.AvailabilityAnnotations, owner, protocolAvailability);
        var name = NameProvider.ParserNameToSwift(property);
        var type = GetSwiftTypeNameForDeclaration(property.SwiftTypeSpec);
        if (ReverseDispatchDefaults.HasSetter(property))
        {
            writer.WriteLine($"var {name}: {type} {{");
            writer.WriteLine($"    get {{ _sbInner.{name} }}");
            writer.WriteLine($"    set {{ _sbInner.{name} = newValue }}");
            writer.WriteLine("}");
        }
        else
        {
            writer.WriteLine($"var {name}: {type} {{ _sbInner.{name} }}");
        }
    }

    private void EmitForwardedMethod(SwiftWriter writer, MethodDecl method, ProtocolDecl owner,
        IReadOnlyList<AvailabilityAnnotation>? protocolAvailability)
    {
        EmitForwardedMemberAvailability(writer, method.AvailabilityAnnotations, owner, protocolAvailability);
        var internalNames = BuildSwiftParameterNames(method);
        var parameters = new List<string>();
        for (int i = 1; i < method.CSSignature.Count; i++)
        {
            var param = method.CSSignature[i];
            var paramType = SwiftTypeNameHelper.RenderParameterTypeForDeclaration(param.SwiftTypeSpec, GetSwiftTypeNameForDeclaration);
            if (param.SwiftTypeSpec is ClosureTypeSpec closure && closure.IsEscaping && !paramType.Contains("@escaping"))
                paramType = $"@escaping {paramType}";
            parameters.Add(RenderParameter(GetSwiftParameterLabel(param, i), internalNames[i - 1], paramType));
        }
        var returnSpec = method.CSSignature.FirstOrDefault()?.SwiftTypeSpec;
        var hasReturn = returnSpec != null && !returnSpec.IsEmptyTuple;
        var returnDecl = hasReturn ? $" -> {GetSwiftTypeNameForDeclaration(returnSpec)}" : "";
        // A requirement lifted to async by the protocol's actor is synchronous as Swift declares it,
        // and the forwarding type shares that actor: declaring the witness async would not witness
        // it, and awaiting the call would let a same-named async extension member take it.
        var isAsync = SwiftOverloadCallPinning.IsDeclaredAsync(method);
        var asyncDecl = isAsync ? " async" : "";
        var throwsDecl = RenderThrowsClause(method, method.Throws);
        var effects = (method.Throws ? "try " : "") + (isAsync ? "await " : "");
        var name = NameProvider.ParserNameToSwift(method);
        writer.WriteLine($"func {name}({string.Join(", ", parameters)}){asyncDecl}{throwsDecl}{returnDecl} {{");
        writer.WriteLine($"    {effects}_sbInner.{BuildForwardedCall(method, internalNames)}");
        writer.WriteLine("}");
    }

    private static void EmitForwardedMemberAvailability(SwiftWriter writer,
        IReadOnlyList<AvailabilityAnnotation>? memberAnnotations, ProtocolDecl owner,
        IReadOnlyList<AvailabilityAnnotation>? protocolAvailability)
    {
        var merged = WrapperEmitterHelpers.MergeAvailabilityFromAncestors(memberAnnotations, owner);
        WrapperEmitterHelpers.EmitSwiftAvailabilityDelta(
            writer, WrapperEmitterHelpers.DeclaredAvailability(merged), protocolAvailability);
    }

    private static string RenderParameter(string label, string internalName, string type)
    {
        if (label == "_")
            return $"_ {internalName}: {type}";
        if (label == internalName)
            return $"{internalName}: {type}";
        return $"{label} {internalName}: {type}";
    }

    /// <summary><c>name(label: arg, arg2)</c> for a call that passes every parameter through.</summary>
    private static string BuildForwardedCall(MethodDecl method, IReadOnlyList<string> internalNames)
    {
        var args = new List<string>();
        for (int i = 1; i < method.CSSignature.Count; i++)
        {
            var label = GetSwiftParameterLabel(method.CSSignature[i], i);
            var value = NameProvider.EscapeSwiftKeyword(internalNames[i - 1]);
            if (method.CSSignature[i].IsInOut)
                value = "&" + value;
            args.Add(label == "_" ? value : $"{label}: {value}");
        }
        return $"{NameProvider.ParserNameToSwift(method)}({string.Join(", ", args)})";
    }

    private static string MemberName(BaseDecl member) => member switch
    {
        MethodDecl m => m.Name,
        PropertyDecl p => p.Name,
        _ => member.ToString() ?? "?",
    };

    /// <summary>
    /// Emits the leading statement of a method witness for a defaulted requirement: when the C#
    /// implementation does not implement the member, run Swift's default (or return, for a void
    /// member whose default cannot be reached) instead of calling C#. Emits nothing for a member
    /// that is not a defaulted requirement of <paramref name="protocolDecl"/>, or whose verdict
    /// needs a value nothing can supply.
    /// </summary>
    private void EmitDefaultedMethodPrologue(SwiftWriter writer, MethodDecl method, ProtocolDecl protocolDecl,
        IReadOnlyList<string> internalNames, bool allowBoxed)
    {
        var requirement = _currentDefaultsPlan?.Find(method);
        if (requirement == null || !ReferenceEquals(_currentDefaultsPlan!.Protocol, protocolDecl))
            return;
        if (requirement.Verdict == DefaultedRequirementVerdict.Boxed && allowBoxed)
        {
            OpenDefaultsQuery(writer, protocolDecl, requirement);
            var binding = method.IsMutating ? "var" : "let";
            writer.WriteLine($"{binding} __sbDefault = {ReverseDispatchDefaults.ForwardingTypeName(protocolDecl, requirement.Ordinal)}(self)");
            writer.WriteLine($"return __sbDefault.{BuildForwardedCall(method, internalNames)}");
            CloseDefaultsQuery(writer, requirement);
        }
        else if (requirement.Verdict == DefaultedRequirementVerdict.VoidNoOp)
        {
            // A void member whose default cannot be reached: an omitted callback does nothing.
            OpenDefaultsQuery(writer, protocolDecl, requirement);
            writer.WriteLine("return");
            CloseDefaultsQuery(writer, requirement);
        }
    }

    /// <summary>Property-getter counterpart of <see cref="EmitDefaultedMethodPrologue"/>.</summary>
    private void EmitDefaultedPropertyGetterPrologue(SwiftWriter writer, PropertyDecl property, ProtocolDecl protocolDecl)
    {
        var requirement = _currentDefaultsPlan?.Find(property);
        if (requirement is not { Verdict: DefaultedRequirementVerdict.Boxed }
            || !ReferenceEquals(_currentDefaultsPlan!.Protocol, protocolDecl))
            return;
        OpenDefaultsQuery(writer, protocolDecl, requirement);
        writer.WriteLine($"return {ReverseDispatchDefaults.ForwardingTypeName(protocolDecl, requirement.Ordinal)}(self).{NameProvider.ParserNameToSwift(property)}");
        CloseDefaultsQuery(writer, requirement);
    }

    /// <summary>Property-setter counterpart of <see cref="EmitDefaultedMethodPrologue"/>.</summary>
    private void EmitDefaultedPropertySetterPrologue(SwiftWriter writer, PropertyDecl property, ProtocolDecl protocolDecl)
    {
        var requirement = _currentDefaultsPlan?.Find(property);
        if (requirement is not { Verdict: DefaultedRequirementVerdict.Boxed }
            || !ReferenceEquals(_currentDefaultsPlan!.Protocol, protocolDecl))
            return;
        OpenDefaultsQuery(writer, protocolDecl, requirement);
        writer.WriteLine($"var __sbDefault = {ReverseDispatchDefaults.ForwardingTypeName(protocolDecl, requirement.Ordinal)}(self)");
        writer.WriteLine($"__sbDefault.{NameProvider.ParserNameToSwift(property)} = newValue");
        writer.WriteLine("return");
        CloseDefaultsQuery(writer, requirement);
    }

    /// <summary>
    /// Records that the witness of <paramref name="member"/>, when it is a defaulted requirement of
    /// the protocol being emitted, fans out across protocols and so has no prologue.
    /// </summary>
    private void NoteSharedDefaultsWitness(BaseDecl member)
    {
        if (_currentDefaultsPlan?.Find(member) is { } requirement)
            _currentDefaultsUnhandledReasons.TryAdd(requirement.Ordinal, SharedWitnessReason);
    }

    private void OpenDefaultsQuery(SwiftWriter writer, ProtocolDecl protocolDecl, DefaultedRequirement requirement)
    {
        var query = ReverseDispatchDefaults.QueryGlobalName(protocolDecl);
        writer.WriteLine($"if let __sbImplements = {query}, __sbImplements(Swift.Unmanaged.passUnretained(self).toOpaque(), {requirement.Ordinal}) == 0 {{");
        writer.Indent++;
    }

    private void CloseDefaultsQuery(SwiftWriter writer, DefaultedRequirement requirement)
    {
        writer.Indent--;
        writer.WriteLine("}");
        _currentDefaultsHandled.Add(requirement.Ordinal);
    }

    /// <summary>
    /// After the conformance extension: emits the query global the prologues read and the
    /// <c>@_cdecl</c> setter the C# proxy registers its query through, and records which ordinals
    /// the witnesses consult so the C# side refuses, at wrap time, an implementation that omits any
    /// other defaulted requirement. Emits nothing when no witness consults the query.
    /// </summary>
    private void EmitDefaultsQueryRegistration(SwiftWriter writer, ProtocolDecl protocolDecl)
    {
        var plan = _currentDefaultsPlan;
        _currentDefaultsPlan = null;
        if (plan == null || plan.IsEmpty)
            return;
        var qualifiedName = protocolDecl.SwiftTypeName?.ModuleQualifiedName ?? protocolDecl.Name;
        var handled = _currentDefaultsHandled.ToArray();
        _currentDefaultsHandled.Clear();
        _emissionContext?.RecordReverseDispatchDefaultsUnhandledReasons(qualifiedName, _currentDefaultsUnhandledReasons);
        _currentDefaultsUnhandledReasons.Clear();
        if (handled.Length == 0)
            return;

        var global = ReverseDispatchDefaults.QueryGlobalName(protocolDecl);
        var symbol = ReverseDispatchDefaults.QuerySetterSymbol(protocolDecl);
        var availAnnotations = WrapperEmitterHelpers.MergeAvailabilityFromAncestors(
            protocolDecl.AvailabilityAnnotations, protocolDecl.ParentDecl);
        var availPrefix = WrapperEmitterHelpers.BuildAvailabilityHeredocPrefix(availAnnotations, "            ");
        writer.WriteLines($$"""
            // Registered by the C# proxy: returns 1 when the C# implementation behind the carrier
            // object implements defaulted requirement <ordinal> of {{protocolDecl.Name}}, 0 when it
            // leaves the member to the interface's default body. Unregistered means "implemented".
            private var {{global}}: (@convention(c) (Swift.UnsafeMutableRawPointer, Swift.Int) -> Swift.UInt8)? = nil

            {{availPrefix}}@_cdecl("{{symbol}}")
            public func {{symbol}}(query: Swift.UnsafeRawPointer?) {
                {{global}} = query.map { Swift.unsafeBitCast($0, to: (@convention(c) (Swift.UnsafeMutableRawPointer, Swift.Int) -> Swift.UInt8).self) }
            }

            """);
        _emissionContext?.TryAddMethodWrapperSymbol(symbol);
        _emissionContext?.RecordReverseDispatchDefaultsHandled(qualifiedName, handled);
    }
}
