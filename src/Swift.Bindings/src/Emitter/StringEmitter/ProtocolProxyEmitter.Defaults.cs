// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

namespace BindingsGeneration;

/// <summary>
/// The C# half of reverse dispatch for requirements Swift gives a protocol-extension default
/// (<see cref="ReverseDispatchDefaults"/>). The Swift witness of each such requirement asks the
/// proxy, through a registered query, whether the C# implementation implements the member; when it
/// does not, Swift runs its own default (or, for a void member whose default is out of reach,
/// returns). A value-returning requirement whose witness cannot ask is refused when a C#
/// implementation that omits it is wrapped for Swift, so no path reaches the interface's throwing
/// default body from a Swift callback.
/// </summary>
public partial class ProtocolProxyEmitter
{
    private const string DefaultsProbesField = "s_sbDefaultedRequirements";
    private const string DefaultsQueryReceiver = "__SBImplementsDefaulted";
    private const string DefaultsQuerySetter = "__SBSetDefaultsQuery";
    private const string DefaultsRefusalMethod = "__SBRefuseUnreachableDefaults";
    private const string DefaultsNamesField = "s_sbDefaultedRequirementNames";

    /// <summary>
    /// The C# declaration of every requirement the interface emitted as an extension-default member,
    /// recorded by <see cref="ProtocolHandler"/> while it wrote the interface. Keyed by reference.
    /// </summary>
    internal IReadOnlyDictionary<BaseDecl, DefaultedMemberSignature>? DefaultedMemberSignatures { get; set; }

    private DefaultsProxyState? _defaultsState;

    /// <summary>Whether this proxy declares <c>__SBRefuseUnreachableDefaults</c>.</summary>
    private bool _declaresDefaultsRefusal;

    /// <summary>Same-module ancestor proxies whose refusal the implementation constructor also runs.</summary>
    private IReadOnlyList<ProtocolDecl> _ancestorDefaultsRefusals = [];

    /// <summary>
    /// Interfaces of the other-module ancestors whose registered refusal the implementation
    /// constructor runs (<c>InheritedDefaultsRefusal</c>).
    /// </summary>
    private IReadOnlyList<string> _crossModuleDefaultsRefusals = [];

    /// <summary>
    /// Whether the proxy of <paramref name="protocolDecl"/> declares the wrap-time refusal helper:
    /// a reverse-dispatch proxy of a protocol with a defaulted requirement. Pure, so a child proxy
    /// can decide whether to call an ancestor's helper whichever proxy is emitted first; the helper
    /// is declared (possibly empty) whenever this holds.
    /// </summary>
    internal static bool DeclaresDefaultsRefusal(ProtocolDecl protocolDecl, ITypeDatabase typeDatabase, ModuleEmissionContext ctx) =>
        !ctx.IsImplicitFallback
        && !ctx.IsReadOnlyProxy(protocolDecl.Name)
        && RegistersOwnVtable(protocolDecl, ctx)
        && !ReverseDispatchDefaults.Build(protocolDecl, typeDatabase, ctx.ExtensionDefaultsIndex).IsEmpty;

    /// <summary>
    /// The other-module ancestors of <paramref name="protocolDecl"/> and of every same-module
    /// ancestor, whichever of those has a proxy: a C# implementation of the child implements them
    /// all, and this module's wrapper writes their witnesses.
    /// </summary>
    private List<ProtocolDecl> CollectCrossModuleParentsThroughLocalAncestors(ProtocolDecl protocolDecl)
    {
        var moduleDecl = protocolDecl.ModuleDecl;
        var collected = new List<ProtocolDecl>(CollectCrossModuleParents(protocolDecl));
        if (moduleDecl == null)
            return collected;
        var visited = new HashSet<string>(StringComparer.Ordinal) { protocolDecl.Name };
        var pending = new Queue<ProtocolDecl>();
        pending.Enqueue(protocolDecl);
        while (pending.Count > 0)
        {
            foreach (var inherited in pending.Dequeue().InheritedProtocols)
            {
                if (!string.IsNullOrEmpty(inherited.Module) && inherited.Module != moduleDecl.Name)
                    continue;
                if (!visited.Add(inherited.NameWithoutModule))
                    continue;
                var ancestor = moduleDecl.Protocols.FirstOrDefault(p => p.Name == inherited.NameWithoutModule);
                if (ancestor == null)
                    continue;
                collected.AddRange(CollectCrossModuleParents(ancestor));
                pending.Enqueue(ancestor);
            }
        }
        return collected;
    }

    private sealed record DefaultsProxyState(
        ReverseDispatchDefaultsPlan Plan,
        IReadOnlyList<(DefaultedRequirement Requirement, DefaultedMemberSignature Signature)> Probed,
        bool RegistersQuery,
        IReadOnlyList<(DefaultedRequirement Requirement, DefaultedMemberSignature Signature)> Refused);

    /// <summary>
    /// Computes this proxy's defaulted-requirement state and reports every requirement whose Swift
    /// default a C# implementation cannot reach. Null when the protocol has no defaulted requirement
    /// the interface declares, or the proxy never receives reverse dispatch.
    /// </summary>
    private void PrepareDefaultsState(ProtocolDecl protocolDecl)
    {
        _defaultsState = null;
        _declaresDefaultsRefusal = DeclaresDefaultsRefusal(protocolDecl, _typeDatabase, _emissionContext);
        // A C# implementation of a child interface implements every ancestor interface, and Swift
        // dispatches the ancestor's requirements through the ancestor's witnesses, so wrapping it
        // must also run each ancestor's refusal.
        _ancestorDefaultsRefusals = _isReadOnlyProxy || _emissionContext.IsImplicitFallback
            || protocolDecl.ModuleDecl == null || protocolDecl.InheritedProtocols.Count == 0
            ? []
            : CollectAncestorProxiesForCctorInit(protocolDecl)
                .Where(ancestor => DeclaresDefaultsRefusal(ancestor, _typeDatabase, _emissionContext))
                .ToList();
        // This module's wrapper writes the witnesses of another module's ancestor, and they call C#
        // for every requirement without asking, so any default the implementation leaves to that
        // ancestor's interface is refused. The ancestor's binding knows which members those are; it
        // registers the check, and an older binding that registers none is not checked.
        var crossModuleParents = _isReadOnlyProxy || _emissionContext.IsImplicitFallback
            ? []
            : CollectCrossModuleParentsThroughLocalAncestors(protocolDecl);
        _crossModuleDefaultsRefusals = crossModuleParents
            .Select(parent => NameProvider.GetInterfaceName(
                parent.Name,
                moduleName: parent.ModuleDecl?.Name ?? string.Empty,
                currentModuleName: _moduleName))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (_isReadOnlyProxy || !_setVtableEmitted || _emissionContext.IsImplicitFallback)
            return;
        var signatures = DefaultedMemberSignatures;
        if (signatures == null || signatures.Count == 0)
            return;

        var plan = ReverseDispatchDefaults.Build(protocolDecl, _typeDatabase, _emissionContext.ExtensionDefaultsIndex);
        if (plan.IsEmpty)
            return;

        var qualifiedName = ReverseDispatchDefaults.QualifiedName(protocolDecl);
        var handled = _emissionContext.GetReverseDispatchDefaultsHandled(qualifiedName);
        var probed = new List<(DefaultedRequirement, DefaultedMemberSignature)>();
        var refused = new List<(DefaultedRequirement, DefaultedMemberSignature)>();
        foreach (var requirement in plan.Requirements)
        {
            // A requirement the interface did not emit as a default member has no throwing body for
            // an implementation to inherit: either the interface declares it abstract (every C#
            // implementation supplies it) or not at all.
            if (!signatures.TryGetValue(requirement.Member, out var signature))
                continue;
            probed.Add((requirement, signature));
            if (handled.Contains(requirement.Ordinal))
            {
                if (requirement.Verdict == DefaultedRequirementVerdict.VoidNoOp)
                    ReportUnreachableDefault(protocolDecl, requirement,
                        $"Swift's default cannot run for a C# implementation ({requirement.Reason}); when the implementation omits this void member, the call does nothing.");
                continue;
            }
            // The witness does not consult C# for this requirement (its shape is dispatched by a
            // path the default prologue does not cover), so an implementation that omits it would
            // reach the interface's throwing body from a Swift callback. Refuse it at wrap time.
            refused.Add((requirement, signature));
            var why = requirement.Reason
                ?? _emissionContext.GetReverseDispatchDefaultsUnhandledReason(qualifiedName, requirement.Ordinal)
                ?? "its witness does not consult the C# implementation before calling it";
            ReportUnreachableDefault(protocolDecl, requirement,
                $"Swift's default cannot run for a C# implementation ({why}); a C# implementation that omits this member is refused with NotSupportedException when it is wrapped for Swift.");
        }

        if (probed.Count == 0)
            return;
        _defaultsState = new DefaultsProxyState(plan, probed, handled.Count > 0, refused);
    }

    /// <summary>
    /// The <c>@objc optional</c> requirements the interface declared as no-op default members,
    /// recorded by <see cref="ProtocolHandler"/>. Keyed by reference.
    /// </summary>
    internal IReadOnlySet<BaseDecl>? ObjCOptionalMembers { get; set; }

    /// <summary>
    /// Reports every <c>@objc optional</c> requirement of a protocol whose proxy registers reverse
    /// dispatch. The vtable has no slot for an optional requirement and the EveryProtocol carrier
    /// does not declare it, so Swift sees a C# implementation as not implementing it: an omitted
    /// optional callback does nothing (as it would for a Swift conformer), and an implemented one is
    /// never called.
    /// </summary>
    private void ReportObjCOptionalRequirements(ProtocolDecl protocolDecl)
    {
        if (_isReadOnlyProxy || !_setVtableEmitted)
            return;
        var declared = ObjCOptionalMembers;
        if (declared == null || declared.Count == 0)
            return;
        const string details =
            "@objc optional requirement: the interface declares it as a default member that does nothing, but Swift never calls a C# implementation of it (the callback table has no slot for an optional requirement), and a call through the interface on a Swift-vended value runs the default member rather than Swift's.";
        foreach (var method in protocolDecl.Methods)
        {
            if (method.IsObjCOptional && declared.Contains(method))
                ReportCollector.RecordMemberDegraded(method, protocolDecl, SkipReason.ObjCOptionalRequirementNotDispatched, details);
        }
        foreach (var property in protocolDecl.Properties)
        {
            if (property.IsObjCOptional && declared.Contains(property))
                ReportCollector.RecordMemberDegraded(property, protocolDecl, SkipReason.ObjCOptionalRequirementNotDispatched, details);
        }
    }

    private static void ReportUnreachableDefault(ProtocolDecl protocolDecl, DefaultedRequirement requirement, string details)
    {
        switch (requirement.Member)
        {
            case MethodDecl method:
                ReportCollector.RecordMemberDegraded(method, protocolDecl, SkipReason.ProtocolExtensionDefaultUnreachable, details);
                break;
            case PropertyDecl property:
                ReportCollector.RecordMemberDegraded(property, protocolDecl, SkipReason.ProtocolExtensionDefaultUnreachable, details);
                break;
        }
    }

    /// <summary>
    /// Emits the probe delegate types, the probe set, the implementation query receiver Swift calls
    /// and the wrap-time refusal helper.
    /// </summary>
    private void EmitDefaultedRequirementMembers(CSharpWriter writer, string interfaceName)
    {
        var state = _defaultsState;
        if (state != null)
            EmitDefaultedRequirementProbes(writer, interfaceName, state);
        if (!_declaresDefaultsRefusal)
            return;

        // Declared whenever DeclaresDefaultsRefusal holds, even empty, because a child proxy calls it.
        writer.WriteLine("/// <summary>Refuses an implementation that omits a defaulted requirement no Swift path can run for it.</summary>");
        writer.WriteLine($"internal static void {DefaultsRefusalMethod}({interfaceName} implementation)");
        writer.WriteLine("{");
        writer.Indent++;
        foreach (var (requirement, signature) in state?.Refused ?? [])
            writer.WriteLine($"{DefaultsProbesField}.ThrowIfNotImplemented(implementation, {requirement.Ordinal}, \"{signature.Name}\");");
        writer.Indent--;
        writer.WriteLine("}");
        writer.WriteLine();
    }

    private void EmitDefaultedRequirementProbes(CSharpWriter writer, string interfaceName, DefaultsProxyState state)
    {

        writer.WriteLine("// Requirements Swift gives a protocol-extension default. Each probe binds the member through");
        writer.WriteLine("// the interface, so it tells a C# implementation of the member from the interface's default");
        writer.WriteLine("// body; the Swift witness asks before calling C# and runs Swift's own default when it is not");
        writer.WriteLine("// implemented.");
        foreach (var (requirement, signature) in state.Probed)
        {
            var delegateName = $"__SBDefaultProbe{requirement.Ordinal}";
            if (signature.IsProperty)
                writer.WriteLine($"private delegate {signature.TypeName} {delegateName}();");
            else
                writer.WriteLine($"private delegate {signature.TypeName} {delegateName}({signature.Parameters});");
        }

        var probeCount = state.Plan.Requirements.Count;
        // A probe only binds a delegate to the member; it never calls it, so a member introduced
        // after the deployment target is safe to name here.
        writer.WriteLine("#pragma warning disable CA1416");
        var byOrdinal = state.Probed.ToDictionary(p => p.Requirement.Ordinal);
        writer.WriteLine($"private static readonly global::Swift.Runtime.DefaultedRequirementProbes<{interfaceName}> {DefaultsProbesField} = new(new global::System.Func<{interfaceName}, global::System.Delegate?>?[]");
        writer.WriteLine("{");
        writer.Indent++;
        for (int ordinal = 0; ordinal < probeCount; ordinal++)
        {
            if (!byOrdinal.TryGetValue(ordinal, out var entry))
            {
                writer.WriteLine("null,");
                continue;
            }
            var delegateName = $"__SBDefaultProbe{ordinal}";
            var signature = entry.Signature;
            if (signature.IsProperty)
            {
                if (!signature.HasGetter)
                {
                    writer.WriteLine("null,");
                    continue;
                }
                writer.WriteLine($"static implementation => global::System.Delegate.CreateDelegate(typeof({delegateName}), implementation, typeof({interfaceName}).GetProperty(\"{signature.Name}\")!.GetMethod!),");
            }
            else
            {
                writer.WriteLine($"static implementation => ({delegateName})implementation.{signature.Name},");
            }
        }
        writer.Indent--;
        writer.WriteLine("});");
        writer.WriteLine("#pragma warning restore CA1416");
        writer.WriteLine($"private static readonly string?[] {DefaultsNamesField} = new string?[] {{ {string.Join(", ", Enumerable.Range(0, probeCount).Select(o => byOrdinal.TryGetValue(o, out var e) ? $"\"{e.Signature.Name}\"" : "null"))} }};");
        writer.WriteLine();

        if (state.RegistersQuery)
        {
            writer.WriteLine("[global::System.Runtime.InteropServices.UnmanagedCallersOnly(CallConvs = new[] { typeof(global::System.Runtime.CompilerServices.CallConvCdecl) })]");
            writer.WriteLine($"private static byte {DefaultsQueryReceiver}(global::System.IntPtr handle, nint ordinal)");
            writer.WriteLine("{");
            writer.Indent++;
            // Any doubt answers "implemented", which calls C# exactly as the witness did before.
            writer.WriteLine("try");
            writer.WriteLine("{");
            writer.Indent++;
            writer.WriteLine($"var impl = global::Swift.Runtime.ProxyLifetimeTracker.ResolveImpl<{interfaceName}>(handle);");
            writer.WriteLine("if (impl is null)");
            writer.Indent++;
            writer.WriteLine("return 1;");
            writer.Indent--;
            writer.WriteLine($"return {DefaultsProbesField}.IsImplemented(impl, (int)ordinal) ? (byte)1 : (byte)0;");
            writer.Indent--;
            writer.WriteLine("}");
            writer.WriteLine("catch (global::System.Exception)");
            writer.WriteLine("{");
            writer.Indent++;
            writer.WriteLine("return 1;");
            writer.Indent--;
            writer.WriteLine("}");
            writer.Indent--;
            writer.WriteLine("}");
            writer.WriteLine();
        }
    }

    /// <summary>The query registration statement for <c>InitializeVtable</c>, or null.</summary>
    private string? DefaultsQueryRegistrationStatement() =>
        _defaultsState?.RegistersQuery == true
            ? $"NativeMethods.{DefaultsQuerySetter}((global::System.IntPtr)(delegate* unmanaged[Cdecl]<global::System.IntPtr, nint, byte>)&{DefaultsQueryReceiver});"
            : null;

    /// <summary>
    /// The statement for <c>InitializeVtable</c> that registers this interface's check for a protocol
    /// of another module that inherits it (every omitted default is refused there), or null.
    /// </summary>
    private string? InheritedDefaultsRefusalRegistrationStatement(string interfaceName) =>
        _defaultsState == null
            ? null
            : $"global::Swift.Runtime.InheritedDefaultsRefusal.Register<{interfaceName}>(static implementation => {DefaultsProbesField}.ThrowIfAnyNotImplemented(implementation, {DefaultsNamesField}));";

    /// <summary>Emits the P/Invoke that registers the query, into <c>NativeMethods</c>.</summary>
    private void EmitDefaultsQuerySetterDeclaration(CSharpWriter writer, ProtocolDecl protocolDecl, string wrapperLibPath)
    {
        if (_defaultsState?.RegistersQuery != true)
            return;
        PInvokeEmitHelper.EmitDeclaration(writer, new PInvokeEmissionInfo
        {
            LibraryPath = wrapperLibPath,
            EntryPoint = ReverseDispatchDefaults.QuerySetterSymbol(protocolDecl),
            MethodName = DefaultsQuerySetter,
            ReturnType = "void",
            ParametersString = "IntPtr query",
            CallingConvention = PInvokeCallingConvention.Cdecl,
            Visibility = PInvokeVisibility.Public
        });
        writer.WriteLine();
    }

    /// <summary>
    /// The wrap-time refusal lines appended to the implementation constructor's argument check
    /// (each with its leading newline): this proxy's own refusal, then each ancestor's.
    /// </summary>
    private string DefaultsRefusalConstructorSuffix()
    {
        var suffix = new System.Text.StringBuilder();
        if (_defaultsState?.Refused.Count > 0)
            suffix.Append($"\n    {DefaultsRefusalMethod}(implementation);");
        foreach (var ancestor in _ancestorDefaultsRefusals)
            suffix.Append($"\n    {GetProxyClassName(ancestor)}.{DefaultsRefusalMethod}(implementation);");
        foreach (var parentInterface in _crossModuleDefaultsRefusals)
            suffix.Append($"\n    global::Swift.Runtime.InheritedDefaultsRefusal.Refuse<{parentInterface}>(implementation);");
        return suffix.ToString();
    }
}
