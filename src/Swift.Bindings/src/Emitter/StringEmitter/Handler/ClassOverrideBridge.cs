// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System.Text;

namespace BindingsGeneration;

/// <summary>
/// One generated C# member wired into override dispatch: a forward instance method whose call
/// routes to Swift's implementation (<c>super</c>) when the receiver is a bridge instance, or a
/// constructor that allocates the bridge subclass when the object under construction is a C#
/// subclass that overrides something.
/// </summary>
/// <remarks>
/// <paramref name="Export"/> is the export the rewritten call reaches on a bridge instance when it
/// copies the member's forward wrapper. Null means the export takes the slot's own C shape, which
/// the module writes from the slot types: the forward call then goes through a native thunk, whose
/// C signature is that shape.
/// </remarks>
internal sealed record ClassOverrideHook(ClassDecl Class, MethodDecl Method, string CSharpName, ClassOverrideExport? Export = null);

/// <summary>
/// The export a hooked member's rewritten call reaches on a bridge instance, copied from the
/// member's forward wrapper: the forward P/Invoke's declaration under another name and entry point,
/// and the Swift text of the export, which lowers its arguments and result exactly as the forward
/// wrapper does and differs only in what it calls.
/// </summary>
internal sealed record ClassOverrideExport(
    string EntryPoint, string MethodName, string ReturnType, string Parameters, bool IsUnsafe, string SwiftText);

/// <summary>
/// A forward wrapper's copy for the bridge: the forward wrapper's symbol it was copied from, the
/// copy's entry point, the C# name its P/Invoke takes, and its Swift text.
/// </summary>
internal sealed record ClassOverrideTwin(string ForwardSymbol, string EntryPoint, string MethodName, string SwiftText);

/// <summary>
/// What a forward wrapper emitter changes to write its copy for the bridge: the copy's entry point and
/// C# name, and what it calls in place of the member. For a method or accessor that is the bridge's
/// <c>super</c> requirement <paramref name="Function"/> of <paramref name="Protocol"/>, on the receiver
/// the wrapper rebuilds; for an initializer it is the bridge class, <paramref name="Function"/>.
/// </summary>
internal sealed record ClassOverrideSuperRoute(string EntryPoint, string MethodName, string? Protocol, string Function)
{
    /// <summary>The callee on <paramref name="receiver"/>, the forward wrapper's receiver expression.</summary>
    public string Callee(string receiver) => Protocol is null ? Function : $"({receiver} as! {Protocol}).{Function}";
}

/// <summary>
/// Decides which <c>open</c> Swift classes and members a C# subclass can override with Swift's
/// own calls reaching the override, and rewrites the generated forward calls and constructors
/// that take part in it. <see cref="ClassOverrideBridgeEmitter"/> emits the Swift bridge subclass
/// and the C# dispatch members from the hooks recorded here.
/// </summary>
/// <remarks>
/// <para>
/// For each eligible class the wrapper module gets a <c>final</c> Swift subclass (the bridge) that
/// overrides every dispatched slot. A bridge slot calls the C# receiver when the instance is
/// active and its C# subclass overrides that slot, and Swift's implementation (<c>super</c>)
/// otherwise. A generated constructor allocates the bridge only when the object under
/// construction is a C# subclass that overrides at least one slot, so <c>new B()</c> of the bound
/// class itself is unchanged.
/// </para>
/// <para>
/// A C# override's <c>base</c> call reaches the generated forward method, whose call would dispatch
/// straight back into the bridge. On a bridge instance the forward call therefore goes to an export
/// that calls the bridge's <c>super</c>, which is Swift's implementation.
/// </para>
/// </remarks>
internal static class ClassOverrideBridge
{
    /// <summary>What a slot value is: a scalar, a <c>String</c>, or a reference to a bound class.</summary>
    internal enum SlotKind { Scalar, String, Class }

    /// <summary>
    /// The C# and Swift spellings of one slot parameter or result type: a scalar, a <c>String</c>, or
    /// a reference to a bound pure-Swift class, each possibly optional.
    /// </summary>
    /// <param name="Kind">What the value is.</param>
    /// <param name="BaseSwiftType">The Swift type without the optional, module-qualified.</param>
    /// <param name="BaseCSharpType">The C# type without the optional, global-qualified for a class.</param>
    /// <param name="BaseClrName">The CLR name of <paramref name="BaseCSharpType"/>.</param>
    /// <param name="IsOptional">Whether the value is a Swift <c>Optional</c>.</param>
    internal sealed record SlotType(SlotKind Kind, string BaseSwiftType, string BaseCSharpType, string BaseClrName, bool IsOptional = false)
    {
        public bool IsBool => Kind == SlotKind.Scalar && BaseSwiftType == "Swift.Bool";

        public bool IsClassRef => Kind == SlotKind.Class;

        /// <summary>
        /// Whether the value crosses a C function as itself: a non-optional scalar, or a
        /// non-optional class reference as its object pointer. Only these have a C shape a native
        /// thunk's forward call shares.
        /// </summary>
        public bool IsPlainC => !IsOptional && Kind != SlotKind.String;

        /// <summary>
        /// Whether a parameter crosses a C function as a native thunk's forward call passes it: a
        /// <see cref="IsPlainC"/> value, or an optional class reference as a nullable object pointer.
        /// </summary>
        public bool IsPlainCParameter => IsPlainC || (IsOptional && Kind == SlotKind.Class);

        public string SwiftType => IsOptional ? $"Swift.Optional<{BaseSwiftType}>" : BaseSwiftType;

        public string CSharpType => IsOptional ? BaseCSharpType + "?" : BaseCSharpType;

        /// <summary>
        /// The type <c>typeof</c> names: <c>T?</c> of a value type is <c>Nullable&lt;T&gt;</c>, but a
        /// nullable reference type is the reference type itself.
        /// </summary>
        public string TypeOfName => IsOptional && Kind != SlotKind.Scalar ? BaseCSharpType : CSharpType;

        /// <summary>The CLR name as the SB1004 analyzer spells a parameter: <c>System.Int32?</c> for <c>int?</c>.</summary>
        public string ClrName => IsOptional && Kind == SlotKind.Scalar ? BaseClrName + "?" : BaseClrName;

        /// <summary>
        /// The Swift type a C function takes a <see cref="IsPlainCParameter"/> value as: an object
        /// pointer for a class, nullable for an optional one.
        /// </summary>
        public string SwiftCType => IsClassRef ? (IsOptional ? "Swift.UnsafeMutableRawPointer?" : "Swift.UnsafeMutableRawPointer") : SwiftType;

        /// <summary>The C# type a C function takes a scalar as: <c>bool</c> is a byte.</summary>
        public string ScalarUcoType => IsBool ? "byte" : BaseCSharpType;

        /// <summary>A placeholder value of a scalar, before the receiver writes it.</summary>
        public string ScalarZero => IsBool ? "false" : "0";
    }

    /// <summary>
    /// A slot's resolved shape: its parameter and result types, and for a property accessor the
    /// property it belongs to.
    /// </summary>
    internal sealed record SlotSignature(IReadOnlyList<SlotType> Parameters, SlotType? Result, PropertyAccessor? Accessor);

    /// <summary>The property a slot accessor belongs to, and which accessor it is.</summary>
    internal sealed record PropertyAccessor(PropertyDecl Property, bool IsSetter);

    private static readonly Dictionary<string, string> s_clrNames = new(StringComparer.Ordinal)
    {
        ["nint"] = "System.IntPtr", ["nuint"] = "System.UIntPtr",
        ["sbyte"] = "System.SByte", ["byte"] = "System.Byte",
        ["short"] = "System.Int16", ["ushort"] = "System.UInt16",
        ["int"] = "System.Int32", ["uint"] = "System.UInt32",
        ["long"] = "System.Int64", ["ulong"] = "System.UInt64",
        ["float"] = "System.Single", ["double"] = "System.Double",
        ["bool"] = "System.Boolean",
    };

    private static readonly Dictionary<string, SlotType> s_scalars = BuildScalars();

    private static Dictionary<string, SlotType> BuildScalars()
    {
        var map = new Dictionary<string, SlotType>(StringComparer.Ordinal);
        foreach (var (swift, cs) in SwiftBuilder.SwiftToCSharpType)
            map[swift] = new SlotType(SlotKind.Scalar, swift, cs, s_clrNames[cs]);
        return map;
    }

    private static readonly SlotType s_string = new(SlotKind.String, "Swift.String", "string", "System.String");

    // Resolved per member while the module is emitted; keyed by the declaration object, so
    // concurrent modules never share an entry.
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<MethodDecl, SlotSignature> s_signatures = new();

    /// <summary>
    /// The shape <see cref="IsSwiftOverridable"/> or <see cref="IsBridgeConstructor"/> resolved for
    /// <paramref name="method"/>.
    /// </summary>
    internal static SlotSignature GetSignature(MethodDecl method) =>
        s_signatures.TryGetValue(method, out var signature)
            ? signature
            : throw new InvalidOperationException($"No override slot shape was resolved for '{method.Name}'.");

    /// <summary>The scalar shape of <paramref name="spec"/>, when it is one dispatch supports.</summary>
    internal static bool TryGetScalar(TypeSpec spec, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out SlotType? shape)
    {
        shape = null;
        return spec is NamedTypeSpec named
            && named.GenericParameters.Count == 0
            && s_scalars.TryGetValue(named.Name, out shape);
    }

    /// <summary>
    /// The slot type of <paramref name="spec"/>: a scalar, a <c>String</c>, or a reference to a
    /// pure-Swift, non-generic class declared at the top level of <paramref name="module"/>, or an
    /// <c>Optional</c> of one of them.
    /// </summary>
    internal static bool TryGetSlotType(TypeSpec spec, ModuleDecl? module, ITypeDatabase? typeDatabase, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out SlotType? type)
    {
        if (spec is NamedTypeSpec { Name: "Swift.Optional", GenericParameters.Count: 1 } optional)
        {
            if (!TryGetPlainSlotType(optional.GenericParameters[0], module, typeDatabase, out var wrapped))
            {
                type = null;
                return false;
            }
            type = wrapped with { IsOptional = true };
            return true;
        }
        return TryGetPlainSlotType(spec, module, typeDatabase, out type);
    }

    private static bool TryGetPlainSlotType(TypeSpec spec, ModuleDecl? module, ITypeDatabase? typeDatabase, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out SlotType? type)
    {
        if (TryGetScalar(spec, out type))
            return true;
        if (spec is NamedTypeSpec { Name: "Swift.String", GenericParameters.Count: 0 })
        {
            type = s_string;
            return true;
        }
        if (module is null || typeDatabase is null || spec is not NamedTypeSpec { GenericParameters.Count: 0 } named)
            return false;
        var classDecl = module.Types.OfType<ClassDecl>()
            .FirstOrDefault(c => c.SwiftTypeName.ModuleQualifiedName == named.Name);
        if (classDecl is null || classDecl.IsObjCRooted || classDecl.IsGeneric || classDecl.IsActor
            || classDecl.IsModuleInternal || classDecl.IsSpiProtected
            || !typeDatabase.TryGetTypeRecord(classDecl.SwiftTypeName, out var record))
            return false;
        var name = record.CSharpTypeName.FullyQualifiedName;
        type = new SlotType(SlotKind.Class, named.Name, "global::" + name, name);
        return true;
    }

    /// <summary>True when <paramref name="spec"/> is the empty tuple (a <c>Void</c> result).</summary>
    internal static bool IsVoid(TypeSpec spec) =>
        TypeSpec.IsNullOrEmptyTuple(spec) || spec is NamedTypeSpec { Name: "Swift.Void" };

    /// <summary>
    /// True when <paramref name="classDecl"/> can carry a bridge subclass: an <c>open</c>,
    /// non-generic, pure-Swift class declared at module scope whose whole superclass chain is in
    /// the same module.
    /// </summary>
    internal static bool IsBridgeEligible(ClassDecl classDecl)
    {
        if (!classDecl.IsOpen || classDecl.IsFinal || classDecl.IsActor || classDecl.IsObjCRooted
            || classDecl.IsGeneric || classDecl.IsModuleInternal || classDecl.IsSpiProtected
            || classDecl.IsMainActorIsolated || classDecl.IsCustomActorIsolated
            || classDecl.ParentDecl is not ModuleDecl || classDecl.HasCrossModuleSwiftSuperclass)
            return false;

        for (var ancestor = classDecl.ResolvedSuperclass; ancestor != null; ancestor = ancestor.ResolvedSuperclass)
        {
            if (ancestor.IsObjCRooted || ancestor.IsGeneric || ancestor.HasCrossModuleSwiftSuperclass
                || ancestor.ModuleDecl?.Name != classDecl.ModuleDecl?.Name)
                return false;
        }
        // A superclass the parser could not resolve leaves the chain unknown.
        if (classDecl.SuperclassUsr != null && classDecl.ResolvedSuperclass == null)
            return false;
        return !IsWithdrawn(BridgeUnit(classDecl), classDecl, classDecl.ParentDecl);
    }

    /// <summary>
    /// The recovery unit of <paramref name="classDecl"/>'s bridge subclass: its shell, its table, its
    /// install and allocation exports, the C# dispatch part, and the protocol its super exports
    /// reach Swift's implementations through.
    /// </summary>
    internal static DeclId BridgeUnit(ClassDecl classDecl) =>
        DeclIdFactory.ForOverrideBridge(DeclIdFactory.ForType(classDecl));

    /// <summary>
    /// The recovery unit of the slot <paramref name="method"/> belongs to: the override and the super
    /// export of a method, or of the property an accessor belongs to (Swift overrides a property as
    /// a whole).
    /// </summary>
    internal static DeclId SlotUnit(MethodDecl method) =>
        DeclIdFactory.ForOverrideBridge(GetSignature(method).Accessor is { } accessor
            ? DeclIdFactory.ForProperty(accessor.Property)
            : DeclIdFactory.ForMethod(method));

    /// <summary>
    /// True when an earlier attempt at this module withdrew <paramref name="unit"/> because the
    /// wrapper failed to compile in its text, recording the skip row that says so. The declaration
    /// itself still binds: only its C# override dispatch is gone, so a C# override of it is not
    /// reached from Swift (SB1004 says so where one is declared).
    /// </summary>
    private static bool IsWithdrawn(DeclId unit, BaseDecl declaration, BaseDecl? parent)
    {
        if (!EmitterFaultGate.IsDenied(unit, out var details))
            return false;
        ReportCollector.RecordMemberSkipped(unit, parent ?? declaration.ParentDecl, SkipReason.EmitterFault,
            // The recovery details lead, as on every withdrawal row: they name the compile plane.
            $"{details} Its C# override dispatch is withdrawn; the member binds forward-only.");
        return true;
    }

    /// <summary>
    /// True when <paramref name="method"/> is a slot a C# subclass's override can take over: a
    /// synchronous, non-throwing, non-generic <c>open</c> instance method, or an accessor of an
    /// <c>open</c> instance property, whose parameters and result are scalars, <c>String</c>s or
    /// references to bound pure-Swift classes of the same module, or optionals of them.
    /// </summary>
    /// <remarks>
    /// The one place slot eligibility is decided. Its <c>open</c> fact is the parser's, which takes
    /// the ABI descriptor's <c>isOpen</c> only where the interface declares the member <c>open</c>.
    /// A slot whose bridge text an earlier attempt withdrew (<see cref="SlotUnit"/>) is not one.
    /// Without <paramref name="typeDatabase"/> class references are not recognised.
    /// <para>A defaulted parameter needs nothing more: the shorter C# overloads the binding
    /// projects for it are not virtual and call Swift's member through its dynamic dispatch, which
    /// reaches the bridge's slot and so the override, as Swift's own calls do.</para>
    /// </remarks>
    internal static bool IsSwiftOverridable(MethodDecl method, ITypeDatabase? typeDatabase = null)
    {
        if (method.IsConstructor || method.MethodType != MethodType.Instance || method.IsFinal
            || method.IsAsync || method.Throws || method.IsGeneric
            || method.IsSubscriptAccessor || method.IsModuleInternal || method.IsSpiProtected
            || method.IsActorIsolated || method.IsMainActorIsolated || method.IsSimulatorOnly
            || method.IsExtensionMethod || method.IsProtocolExtensionMethod || method.HasVariadicParameter
            || method.CSSignature.Count == 0
            // super.f(…) would rank a sibling overload above a disfavored one.
            || method.IsDisfavoredOverload
            // The binding leaves out an optional closure it always passes as nil, which the
            // bridge's override would have to declare.
            || method.HasNilOptionalClosures
            || HasDebugParameters(method))
            return false;

        PropertyAccessor? accessor = null;
        if (method.IsAccessor || method.IsSynthesizedAccessor)
        {
            if (!TryGetPropertyAccessor(method, out accessor))
                return false;
        }
        else if (!method.IsOpen)
        {
            return false;
        }
        if (!TryResolveSignature(method, isConstructor: false, accessor, typeDatabase))
            return false;
        var unit = SlotUnit(method);
        return !IsWithdrawn(unit, accessor?.Property ?? (BaseDecl)method, method.ParentDecl);
    }

    /// <summary>
    /// The <c>open</c> instance property <paramref name="method"/> is the getter or setter of, when
    /// the property can be overridden as a whole: every accessor it has is one of its own.
    /// </summary>
    private static bool TryGetPropertyAccessor(MethodDecl method, out PropertyAccessor? accessor)
    {
        accessor = null;
        if (method.ParentDecl is not ClassDecl classDecl)
            return false;
        foreach (var property in classDecl.Properties)
        {
            foreach (var candidate in property.Accessors)
            {
                if (!ReferenceEquals(candidate.Method, method))
                    continue;
                if (!property.IsOpen || property.IsFinal || property.IsStatic || property.IsModuleInternal
                    || property.IsSpiProtected || property.IsActorIsolated || property.IsMainActorIsolated
                    || property.IsObjCDynamic || property.ReferenceOwnership != SwiftReferenceOwnership.Strong
                    // The bridge's override takes one availability for both accessors.
                    || property.SetterAvailabilityAnnotations is { Count: > 0 }
                    || candidate is not (GetAccessorDecl or SetAccessorDecl))
                    return false;
                accessor = new PropertyAccessor(property, candidate is SetAccessorDecl);
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// True when <paramref name="init"/> is an initializer the bridge subclass inherits and the
    /// constructor can allocate the bridge through: synchronous, non-throwing, non-failable, with
    /// parameters of slot types, and designated or inheritable as a convenience initializer. A
    /// copy the binding projects without some defaulted parameters qualifies when the initializer
    /// it leaves them out of does: the bridge inherits the defaults with the initializer.
    /// </summary>
    internal static bool IsBridgeConstructor(MethodDecl init, ClassDecl classDecl, ITypeDatabase? typeDatabase = null)
    {
        var declared = init.DefaultArgumentsOmittedFrom ?? init;
        if (!declared.IsConstructor || declared.IsFailable || declared.Throws || declared.IsAsync || declared.IsGeneric
            || declared.IsModuleInternal || declared.IsSpiProtected || declared.IsSimulatorOnly || declared.HasVariadicParameter
            || declared.IsMainActorIsolated || declared.IsActorIsolated || declared.IsDisfavoredOverload
            || HasDebugParameters(declared))
            return false;
        // A subclass outside the module inherits a convenience initializer only when the class has
        // no designated initializer it cannot see.
        if (declared.InitializerKind != SwiftInitializerKind.Designated && classDecl.HasMissingDesignatedInitializers)
            return false;
        if (!ReferenceEquals(declared, init) && !TryResolveSignature(declared, isConstructor: true, accessor: null, typeDatabase))
            return false;
        return TryResolveSignature(init, isConstructor: true, accessor: null, typeDatabase);
    }

    /// <summary>
    /// Whether Swift declares <paramref name="method"/> with a <c>#file</c>-style parameter. The
    /// binding drops those from the signature it projects, which the bridge's override must not.
    /// </summary>
    private static bool HasDebugParameters(MethodDecl method) =>
        method.SignatureBeforeDebugStrip != null
        || method.CSSignature.Skip(1).Any(DefaultParameterOverloadEmitter.IsDebugParameter);

    /// <summary>Resolves and records the slot types of <paramref name="method"/>.</summary>
    private static bool TryResolveSignature(MethodDecl method, bool isConstructor, PropertyAccessor? accessor, ITypeDatabase? typeDatabase)
    {
        var module = (method.ParentDecl as ClassDecl)?.ModuleDecl ?? method.ModuleDecl;
        var parameters = new List<SlotType>();
        foreach (var arg in method.CSSignature.Skip(1))
        {
            if (arg.IsInOut || arg.IsGeneric || arg.Ownership != ParameterOwnership.Default)
                return false;
            if (!TryGetSlotType(arg.SwiftTypeSpec, module, typeDatabase, out var type))
                return false;
            parameters.Add(type);
        }
        SlotType? result = null;
        if (!isConstructor)
        {
            var spec = method.CSSignature[0].SwiftTypeSpec;
            if (!IsVoid(spec))
            {
                if (!TryGetSlotType(spec, module, typeDatabase, out var resultType))
                    return false;
                result = resultType;
            }
        }
        // A getter takes nothing and returns the value; a setter takes the value and returns nothing.
        if (accessor is { } a && (a.IsSetter ? parameters.Count != 1 || result != null : parameters.Count != 0 || result == null))
            return false;
        s_signatures.AddOrUpdate(method, new SlotSignature(parameters, result, accessor));
        return true;
    }

    /// <summary>The identifier stem naming <paramref name="classDecl"/> in emitted symbols.</summary>
    internal static string ClassKey(ClassDecl classDecl)
    {
        var name = classDecl.SwiftTypeName.Name;
        var sb = new StringBuilder(name.Length);
        foreach (var c in name)
            sb.Append(char.IsAsciiLetterOrDigit(c) ? c : '_');
        return $"{sb}_{EmitterUtility.DeterministicHash8(classDecl.SwiftTypeName.ModuleQualifiedName)}";
    }

    /// <summary>
    /// The Swift identity of a member within its class: its name, argument labels and types, and
    /// its result type, which Swift also overloads on. Names the member's generated functions.
    /// </summary>
    internal static string SlotKey(MethodDecl method)
    {
        var result = method.CSSignature[0].SwiftTypeSpec;
        return $"{OverrideKey(method)}->{(IsVoid(result) ? "()" : KeyType(result))}";
    }

    /// <summary>A slot type's spelling in a key: the full type, generic arguments included.</summary>
    private static string KeyType(TypeSpec spec) =>
        spec is NamedTypeSpec { GenericParameters.Count: 0 } named ? named.Name : spec.ToString();

    /// <summary>
    /// The member of a class chain a declaration overrides: its name, argument labels and types.
    /// An override may narrow the result type, so the result is not part of it.
    /// </summary>
    internal static string OverrideKey(MethodDecl method)
    {
        var sb = new StringBuilder();
        if (method.IsAccessor || method.IsSynthesizedAccessor)
            sb.Append(method.Name.EndsWith("_Set", StringComparison.Ordinal) ? "set:" : "get:");
        sb.Append(method.GetSwiftName());
        sb.Append('(');
        foreach (var arg in method.CSSignature.Skip(1))
            sb.Append(SwiftLabel(arg)).Append(':').Append(KeyType(arg.SwiftTypeSpec)).Append(',');
        sb.Append(')');
        return sb.ToString();
    }

    internal static string SlotHash(MethodDecl method) => EmitterUtility.DeterministicHash8(SlotKey(method));

    /// <summary>The Swift argument label of <paramref name="arg"/>, or <c>_</c> when unlabeled.</summary>
    internal static string SwiftLabel(ArgumentDecl arg)
    {
        var label = CdeclParamMapper.BuildSwiftCallArgLabel(arg);
        return label.Length == 0 ? "_" : label.Substring(0, label.Length - 2);
    }

    internal static string ModuleName(ClassDecl classDecl) => classDecl.ModuleDecl!.Name;

    internal static string SuperEntryPoint(ClassDecl declaring, MethodDecl method) =>
        $"SBW_{ModuleName(declaring)}_OverrideSuper_{ClassKey(declaring)}_{SlotHash(method)}";

    internal static string SuperMethodName(MethodDecl method) => $"__SBOverrideSuper_{SlotHash(method)}";

    internal static string SuperProtocol(ClassDecl c) => $"__SBOverrideSuper_{ClassKey(c)}";

    internal static string SuperRequirement(ClassDecl c, MethodDecl m) => $"__sbSuper_{ClassKey(c)}_{SlotHash(m)}";

    internal static string BridgeClass(ClassDecl c) => $"__SBOverride_{ClassKey(c)}";

    /// <summary>
    /// The entry point of the export that allocates the bridge through the initializer a forward
    /// constructor wrapper calls, copied from that wrapper (<paramref name="forwardSymbol"/>).
    /// </summary>
    internal static string CopiedInitEntryPoint(ClassDecl c, string forwardSymbol) =>
        $"SBW_{ModuleName(c)}_OverrideNew_{ClassKey(c)}_{EmitterUtility.DeterministicHash8(forwardSymbol)}";

    internal static string CopiedInitMethodName(string forwardSymbol) =>
        $"__SBOverrideNew_{EmitterUtility.DeterministicHash8(forwardSymbol)}";

    /// <summary>
    /// What the forward wrapper of <paramref name="env"/>'s member, named <paramref name="forwardSymbol"/>,
    /// changes to write the copy a bridge instance's call reaches, or null when the member can take no
    /// part in override dispatch: a slot of a bridge-eligible class, or an initializer the bridge
    /// inherits. The copy is recorded either way; it is written into the module only if the member's
    /// C# call is rewritten to reach it.
    /// </summary>
    internal static ClassOverrideSuperRoute? TryGetSuperRoute(
        SwiftWriter forwardWriter, MethodEnvironment env, ModuleEmissionContext? ctx, string forwardSymbol)
    {
        var method = env.MethodDecl;
        // A discarding writer means the forward wrapper is not written either.
        if (forwardWriter.IsDiscarding || ctx is null || ctx.IsImplicitFallback || env.PInvokeHelperContext != null
            || env.ParentDecl is not ClassDecl classDecl || !IsBridgeEligible(classDecl))
            return null;
        if (method.IsConstructor)
        {
            var declared = method.DefaultArgumentsOmittedFrom ?? method;
            if (!IsDeclaredMember(declared, classDecl) || !IsBridgeConstructor(method, classDecl, env.TypeDatabase))
                return null;
            return new ClassOverrideSuperRoute(
                CopiedInitEntryPoint(classDecl, forwardSymbol), CopiedInitMethodName(forwardSymbol), null, BridgeClass(classDecl));
        }
        if (!IsDeclaredMember(method, classDecl) || !IsSwiftOverridable(method, env.TypeDatabase))
            return null;
        return new ClassOverrideSuperRoute(
            SuperEntryPoint(classDecl, method), SuperMethodName(method), SuperProtocol(classDecl), SuperRequirement(classDecl, method));
    }

    /// <summary>
    /// Records the copy of a forward wrapper a route names, rendered by <paramref name="render"/> into
    /// a writer of its own.
    /// </summary>
    internal static void RecordTwin(ModuleEmissionContext ctx, MethodDecl method, string forwardSymbol, ClassOverrideSuperRoute route, Action<SwiftWriter> render)
    {
        var text = new StringWriter();
        var writer = new SwiftWriter(text);
        render(writer);
        writer.Flush();
        ctx.RecordClassOverrideTwin(method, new ClassOverrideTwin(forwardSymbol, route.EntryPoint, route.MethodName, text.ToString()));
    }

    internal static string InitKey(MethodDecl init)
    {
        var sb = new StringBuilder("init(");
        foreach (var arg in init.CSSignature.Skip(1))
            sb.Append(SwiftLabel(arg)).Append(':').Append(KeyType(arg.SwiftTypeSpec)).Append(',');
        return sb.Append(')').ToString();
    }

    internal static string InitEntryPoint(ClassDecl classDecl, MethodDecl init) =>
        $"SBW_{ModuleName(classDecl)}_OverrideInit_{ClassKey(classDecl)}_{EmitterUtility.DeterministicHash8(InitKey(init))}";

    internal static string InitMethodName(MethodDecl init) =>
        $"__SBOverrideInit_{EmitterUtility.DeterministicHash8(InitKey(init))}";

    /// <summary>Name of the local a hooked constructor keeps the override mask in.</summary>
    internal const string MaskLocal = "__sbOverrideMask";

    /// <summary>
    /// Whether <paramref name="method"/> is one of <paramref name="classDecl"/>'s own declarations
    /// (a method, initializer or property accessor), not a reduced copy an overload emitter built.
    /// </summary>
    private static bool IsDeclaredMember(MethodDecl method, ClassDecl classDecl) =>
        classDecl.Methods.Any(m => ReferenceEquals(m, method))
        || classDecl.Properties.Any(p => p.Accessors.Any(a => ReferenceEquals(a.Method, method)));

    /// <summary>
    /// Rewrites the native call of a hooked member, or returns false to leave it as emitted.
    /// A forward method's call routes to Swift's implementation on a bridge instance; a
    /// constructor's call allocates the bridge when the object under construction overrides
    /// something. Records the hook so the module emits the matching bridge and dispatch members.
    /// </summary>
    /// <remarks>
    /// The rewritten call reaches a copy of the member's forward wrapper when its emitter recorded
    /// one, with the forward call's own arguments: the copy and its P/Invoke share the forward
    /// wrapper's C signature by construction, whatever the forward lowering of a <c>String</c> or an
    /// optional. Without a copy, a member whose values all cross a C function as themselves (and a
    /// method's optional class argument as a nullable object pointer) reaches an export of the slot's
    /// own C shape, which is the signature of the native thunk such a member calls. Any other member
    /// is left as emitted.
    /// <para>A constructor projected without some of its initializer's defaulted parameters takes
    /// part as well: the initializer it calls is the bridge's too. A method's shorter projection does
    /// not need to: it calls Swift's member through a shim whose dynamic dispatch reaches the bridge's
    /// slot.</para>
    /// </remarks>
    internal static bool TryRewriteCall(
        MethodEnvironment env, string statement, ModuleEmissionContext? emissionContext,
        bool emittingInitFactory, Signature? pInvokeSignature, out IReadOnlyList<string> lines)
    {
        lines = Array.Empty<string>();
        var method = env.MethodDecl;
        if (emissionContext is null || emissionContext.IsImplicitFallback || emittingInitFactory
            || env.PInvokeHelperContext != null
            || env.ParentDecl is not ClassDecl classDecl || !IsBridgeEligible(classDecl)
            || WrapperValidation.GetCallingConvention(method) != PInvokeCallingConvention.Cdecl)
            return false;

        var isConstructor = method.IsConstructor;
        // Only the member's own projection, or a constructor's shorter one: a method's
        // default-argument overload forwards plainly.
        var declared = isConstructor ? method.DefaultArgumentsOmittedFrom ?? method : method;
        if (!IsDeclaredMember(declared, classDecl))
            return false;
        if (isConstructor ? !IsBridgeConstructor(method, classDecl, env.TypeDatabase) : !IsSwiftOverridable(method, env.TypeDatabase))
            return false;
        var signature = GetSignature(method);
        // An accessor's C# backing method is the property's name with a _Get or _Set suffix.
        if (signature.Accessor is { } accessor
            && !env.CSharpMethodName.EndsWith(accessor.IsSetter ? "_Set" : "_Get", StringComparison.Ordinal))
            return false;

        if (!TrySplitCall(statement, out var prefix, out var callee, out var args, out var suffix))
            return false;

        ClassOverrideExport? export = null;
        if (emissionContext.TryGetClassOverrideTwin(method, out var twin)
            && twin.ForwardSymbol == env.EmissionSymbol && pInvokeSignature != null)
        {
            var (returnType, carriers) = pInvokeSignature.WithResultTupleCarrier(twin.MethodName);
            if (carriers.Count > 0 || args.Count != pInvokeSignature.Parameters.Count)
                return false;
            var parameters = pInvokeSignature.PInvokeParametersString();
            export = new ClassOverrideExport(
                twin.EntryPoint, twin.MethodName, returnType, parameters,
                parameters.Contains('*') || returnType.Contains('*'),
                twin.SwiftText);
        }
        // A constructor's shorter projection calls the initializer through a shim only a copy of its
        // wrapper reproduces.
        else if (!ReferenceEquals(declared, method)
            || !signature.Parameters.All(p => isConstructor ? p.IsPlainC : p.IsPlainCParameter)
            || signature.Result is { IsPlainC: false })
        {
            return false;
        }

        var swiftParamCount = method.CSSignature.Count - 1;
        string replacement;
        if (isConstructor)
        {
            if (export == null && args.Count != swiftParamCount)
                return false;
            var call = $"{callee}({string.Join(", ", args)})";
            var bridged = $"{export?.MethodName ?? InitMethodName(method)}({string.Join(", ", args)})";
            replacement = $"({MaskLocal} == 0 ? {call} : {bridged})";
            lines = new[]
            {
                $"var {MaskLocal} = __SBOverrideBegin(this);",
                prefix + replacement + suffix,
            };
        }
        else
        {
            if ((export == null && args.Count != swiftParamCount + 1) || !args[^1].Contains("DangerousGetHandle()", StringComparison.Ordinal))
                return false;
            var call = $"{callee}({string.Join(", ", args)})";
            var bridged = $"{export?.MethodName ?? SuperMethodName(method)}({string.Join(", ", args)})";
            // A call made as a statement: a void member's, or one whose wrapper writes the result
            // through a pointer the caller reads afterwards.
            var isStatement = prefix.Trim().Length == 0 && suffix.Trim() == ";";
            if (IsVoid(method.CSSignature[0].SwiftTypeSpec) && !isStatement)
                return false;
            if (isStatement)
            {
                lines = new[]
                {
                    "if (_handle.IsOverrideBridged)",
                    $"    {bridged};",
                    "else",
                    $"    {call};",
                };
            }
            else
            {
                lines = new[] { $"{prefix}(_handle.IsOverrideBridged ? {bridged} : {call}){suffix}" };
            }
        }

        emissionContext.RecordClassOverrideHook(new ClassOverrideHook(classDecl, method, env.CSharpMethodName, export));
        return true;
    }

    /// <summary>The statement that activates dispatch at the end of a hooked constructor.</summary>
    internal static string ActivationStatement =>
        $"if ({MaskLocal} != 0) __SBOverrideActivate(this, _handle, {MaskLocal});";

    /// <summary>
    /// Splits <c>prefix callee(args) suffix</c> at the first <c>PInvoke_</c> call, with the
    /// arguments split at top-level commas.
    /// </summary>
    internal static bool TrySplitCall(string statement, out string prefix, out string callee, out List<string> args, out string suffix)
    {
        prefix = callee = suffix = string.Empty;
        args = new List<string>();
        var start = statement.IndexOf("PInvoke_", StringComparison.Ordinal);
        if (start < 0 || (start > 0 && (char.IsLetterOrDigit(statement[start - 1]) || statement[start - 1] == '_' || statement[start - 1] == '.')))
            return false;
        var open = statement.IndexOf('(', start);
        if (open < 0)
            return false;
        callee = statement.Substring(start, open - start);
        if (callee.Any(c => !(char.IsLetterOrDigit(c) || c == '_')))
            return false;

        var depth = 0;
        var argStart = open + 1;
        for (var i = open; i < statement.Length; i++)
        {
            var c = statement[i];
            if (c is '(' or '[' or '{')
            {
                depth++;
            }
            else if (c is ')' or ']' or '}')
            {
                depth--;
                if (depth == 0)
                {
                    var last = statement.Substring(argStart, i - argStart).Trim();
                    if (last.Length > 0 || args.Count > 0)
                        args.Add(last);
                    prefix = statement.Substring(0, start);
                    suffix = statement.Substring(i + 1);
                    return args.All(a => a.Length > 0) && !suffix.Contains("PInvoke_", StringComparison.Ordinal);
                }
            }
            else if (c == ',' && depth == 1)
            {
                args.Add(statement.Substring(argStart, i - argStart).Trim());
                argStart = i + 1;
            }
            else if (c is '"' or '\'')
            {
                return false;
            }
        }
        return false;
    }
}
