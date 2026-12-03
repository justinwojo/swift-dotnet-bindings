// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

namespace BindingsGeneration;

public partial class ProtocolProxyEmitter
{
    private const string CompositionStubMessage =
        "This member of a Swift protocol composition has no proxy to answer it; it always throws on this type.";

    private const string CompositionStubThrowText = "Cannot access member on Swift-backed composition existential.";

    /// <summary>
    /// Emits the members of a composition proxy (<c>any A &amp; B &amp; …</c>, C# <c>IAAndB : IA, IB</c>):
    /// every member of each composed protocol and of the protocols it inherits, forwarded to Swift.
    /// A composition's container holds one value and a witness table per member protocol, so each
    /// member protocol's members are answered by that protocol's own proxy over a view of the value
    /// beside the protocol's witness table (<c>SwiftProtocolRegistry.CompositionMember</c>, which
    /// looks it up from the value's dynamic type), exactly as on a Swift-vended <c>any A</c>. A
    /// setter or mutating method runs on a view that owns a copy of the value, and its result is
    /// copied back, as a child proxy does for an inherited member (see
    /// <see cref="TryEmitInheritedView"/>): Swift then never stores into the composition's own
    /// container, so a Dispose during the call has no store to wait for.
    /// </summary>
    /// <remarks>
    /// A member protocol with no proxy keeps throwing stubs. So does every member of a composition
    /// with a class-bound or Objective-C member protocol, or one whose member protocols are not all
    /// resolved: such a composition is a class existential in Swift, which the opaque
    /// <c>ExistentialContainerN</c> the proxy holds does not describe, so no view of it is sound.
    /// </remarks>
    /// <param name="writer">The writer, inside the composition proxy class body.</param>
    /// <param name="parentInterfaces">The composition interface's base interfaces, one per member protocol.</param>
    /// <param name="moduleDecl">The module being emitted.</param>
    /// <param name="containerType">The proxy's container type (<c>Swift.Runtime.ExistentialContainerN</c>).</param>
    internal void EmitCompositionMemberImplementations(CSharpWriter writer, IReadOnlyList<string> parentInterfaces,
        ModuleDecl moduleDecl, string containerType)
    {
        var members = new List<ProtocolDecl>();
        foreach (var interfaceName in parentInterfaces)
        {
            if (ResolveCompositionMember(interfaceName, moduleDecl) is { } member)
                members.Add(member);
        }
        if (members.Count == 0)
            return;

        var forwardable = members.Count == parentInterfaces.Count
            && members.All(m => !IsProtocolClassBound(m) && !m.IsObjC);

        writer.WriteLine();
        writer.WriteLine(forwardable
            ? "// Composed protocols' members (forwarded through each protocol's proxy over this value)"
            : "// Composed protocols' members (stubs: this composition is not held in the opaque layout)");
        EmitAncestorMemberImplementations(writer, members, moduleDecl, proxiedProto: null,
            (protocol, index) => forwardable ? TryEmitCompositionView(writer, protocol, index, containerType) : null,
            new HashSet<string>(StringComparer.Ordinal), new Dictionary<string, MethodDecl>(StringComparer.Ordinal),
            new HashSet<string>(StringComparer.Ordinal), CompositionStubMessage, CompositionStubThrowText);
    }

    /// <summary>
    /// The member protocol a composition interface's base names: <c>IName</c> in this module, or
    /// <c>Module.IName</c> in a dependency module.
    /// </summary>
    private static ProtocolDecl? ResolveCompositionMember(string interfaceName, ModuleDecl moduleDecl)
    {
        var dot = interfaceName.LastIndexOf('.');
        var leaf = dot < 0 ? interfaceName : interfaceName[(dot + 1)..];
        var qualifier = dot < 0 ? null : interfaceName[..dot];
        IEnumerable<ProtocolDecl> candidates = moduleDecl.Protocols;
        string candidateModule = moduleDecl.Name;
        if (qualifier != null && qualifier != moduleDecl.Name)
        {
            if (!moduleDecl.DependencyProtocols.TryGetValue(qualifier, out var dependencyProtocols))
                return null;
            candidates = dependencyProtocols;
            candidateModule = qualifier;
        }
        return candidates.FirstOrDefault(p => NameProvider.GetInterfaceName(p.Name, moduleName: candidateModule) == leaf)
            ?? candidates.FirstOrDefault(p => leaf.StartsWith('I') && p.Name == leaf[1..]);
    }

    /// <summary>
    /// Emits the members a composition proxy uses to reach one member protocol's members (see
    /// <see cref="EmitCompositionMemberImplementations"/>), or returns null when the protocol has
    /// no proxy to forward through. Mirrors <see cref="TryEmitInheritedView"/>: the view borrows the
    /// composition's value; a member that can mutate it runs on a view that owns a copy, and the
    /// write-back installs the result before releasing the old value, so a Swift deinit that
    /// disposes this proxy during that release finds it holding the new value.
    /// </summary>
    private InheritedView? TryEmitCompositionView(CSharpWriter writer, ProtocolDecl member, int index, string containerType)
    {
        if (member.AssociatedTypes.Count > 0 || member.SwiftTypeName == null || IsProtocolClassBound(member))
            return null;

        var existentialHandler = new ExistentialHandler(_typeDatabase) { CurrentModuleName = _moduleName };
        var memberList = new ProtocolListTypeSpec(new[] { new NamedTypeSpec(member.SwiftTypeName.ModuleQualifiedName) });
        if (existentialHandler.IsObjCProtocolExistential(memberList)
            || existentialHandler.IsStdlibCodingExistential(memberList)
            || existentialHandler.IsProxyReferenceUnavailable(memberList, _emissionContext)
            || !existentialHandler.TryGetFilteredProxyClassName(memberList, out var proxyClassName))
            return null;
        var memberModule = member.ModuleDecl?.Name ?? member.SwiftTypeName.Module;
        if (string.Equals(memberModule, _moduleName, StringComparison.Ordinal)
            && !_emissionContext.IsImplicitFallback
            && _emissionContext.UsesObjCBase(member.SwiftTypeName.ModuleQualifiedName))
            return null;

        proxyClassName = existentialHandler.QualifyProxyClassName(proxyClassName, memberList);
        var interfaceType = existentialHandler.GetPublicExistentialType(memberList);
        if (interfaceType == "object" || interfaceType == TypeDatabaseExtensions.AnyType.CSharpTypeName.FullyQualifiedName)
            return null;

        var viewMethod = $"__SwiftMemberView{index}";
        var memberView = $"global::Swift.Runtime.SwiftProtocolRegistry.CompositionMember<{interfaceType}, {containerType}>(_swiftContainer)";
        writer.WriteLine();
        writer.WriteLines($$"""
            // {{member.Name}}'s members, answered by its proxy over this value.
            private {{interfaceType}} {{viewMethod}}()
            {
                if (_disposed) throw new global::System.ObjectDisposedException(GetType().Name);
                var view = new {{proxyClassName}}({{memberView}});
                {{DetachViewLine}}
                return view;
            }
            """);

        var canMutate = member.Properties.Any(p => !p.IsStatic && p.Accessors.OfType<SetAccessorDecl>().Any())
            || member.Methods.Any(m => m.IsMutating && m.MethodType != MethodType.Static);
        if (!canMutate)
            return new InheritedView(viewMethod, null, null, interfaceType);

        var mutableViewMethod = $"__SwiftMemberMutableView{index}";
        var writeBackMethod = $"__SwiftMemberWriteBack{index}";
        writer.WriteLines($$"""
            private {{interfaceType}} {{mutableViewMethod}}()
            {
                if (_disposed) throw new global::System.ObjectDisposedException(GetType().Name);
                var borrowed = {{memberView}};
                global::Swift.Runtime.ExistentialContainer1 owned = default;
                global::Swift.Runtime.InteropServices.SwiftMarshal.CopyWireBufferRetains((IntPtr)(&owned), (IntPtr)(&borrowed),
                    global::Swift.Runtime.TypeMetadata.GetExistentialTypeMetadata(1));
                var view = new {{proxyClassName}}(owned, ownsContainer: true);
                {{DetachViewLine}}
                return view;
            }
            private void {{writeBackMethod}}({{interfaceType}} view)
            {
                if (view is not {{proxyClassName}} proxy)
                    return;
                try
                {
                    // A callback during the call may have disposed this proxy, releasing its value.
                    if (_disposed)
                        return;
                    var updated = ((global::Swift.Runtime.ISwiftExistentialConvertible<global::Swift.Runtime.ExistentialContainer1>)proxy).GetExistentialContainer();
                    global::Swift.Runtime.ExistentialContainer1 owned = default;
                    global::Swift.Runtime.InteropServices.SwiftMarshal.CopyWireBufferRetains((IntPtr)(&owned), (IntPtr)(&updated),
                        global::Swift.Runtime.TypeMetadata.GetExistentialTypeMetadata(1));
                    // Hold the new value before releasing the old one: the release can run a deinit
                    // that calls back into C# and disposes this proxy, and that Dispose must release
                    // the value this proxy holds now, not the old one a second time. A mutation keeps
                    // the value's dynamic type, so the metadata and witness tables stay.
                    var previous = _swiftContainer;
                    var ownedPrevious = _ownsContainer;
                    _swiftContainer.Payload0 = owned.Payload0;
                    _swiftContainer.Payload1 = owned.Payload1;
                    _swiftContainer.Payload2 = owned.Payload2;
                    if (!ownedPrevious)
                    {
                        _ownsContainer = true;
                        GC.ReRegisterForFinalize(this);
                    }
                    else
                    {
                        global::Swift.Runtime.InteropServices.SwiftMarshal.DestroyWireBufferRetains((IntPtr)(&previous),
                            global::Swift.Runtime.TypeMetadata.GetExistentialTypeMetadata(previous.Count));
                    }
                }
                finally
                {
                    proxy.Dispose();
                }
            }
            """);
        return new InheritedView(viewMethod, mutableViewMethod, writeBackMethod, interfaceType);
    }
}
