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
internal sealed record ClassOverrideHook(ClassDecl Class, MethodDecl Method, string CSharpName);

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
    /// <summary>
    /// The C# and Swift spellings of one slot parameter or result type: a scalar, or a reference to
    /// a bound pure-Swift class, which crosses the C boundary as an object pointer.
    /// </summary>
    /// <param name="SwiftType">The Swift type, module-qualified.</param>
    /// <param name="CSharpType">The C# type, global-qualified for a class.</param>
    /// <param name="UcoType">The type the C# receiver takes it as.</param>
    /// <param name="SwiftZero">A placeholder value of a scalar result, before the receiver writes it.</param>
    /// <param name="ClrName">The CLR name of the C# type, as the SB1004 analyzer spells a parameter.</param>
    /// <param name="IsClassRef">Whether this is a class reference.</param>
    internal readonly record struct SlotType(
        string SwiftType, string CSharpType, string UcoType, string SwiftZero, string ClrName, bool IsClassRef = false)
    {
        public bool IsBool => SwiftType == "Swift.Bool";

        /// <summary>The Swift type a C function takes this as: an object pointer for a class.</summary>
        public string SwiftCType => IsClassRef ? "Swift.UnsafeMutableRawPointer" : SwiftType;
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
        {
            var isBool = swift == "Swift.Bool";
            map[swift] = new SlotType(swift, cs, isBool ? "byte" : cs, isBool ? "false" : "0", s_clrNames[cs]);
        }
        return map;
    }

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
    internal static bool TryGetScalar(TypeSpec spec, out SlotType shape)
    {
        shape = default;
        return spec is NamedTypeSpec named
            && named.GenericParameters.Count == 0
            && s_scalars.TryGetValue(named.Name, out shape);
    }

    /// <summary>
    /// The slot type of <paramref name="spec"/>: a scalar, or a non-optional reference to a
    /// pure-Swift, non-generic class declared at the top level of <paramref name="module"/>.
    /// </summary>
    internal static bool TryGetSlotType(TypeSpec spec, ModuleDecl? module, ITypeDatabase? typeDatabase, out SlotType type)
    {
        if (TryGetScalar(spec, out type))
            return true;
        if (module is null || typeDatabase is null || spec is not NamedTypeSpec { GenericParameters.Count: 0 } named)
            return false;
        var classDecl = module.Types.OfType<ClassDecl>()
            .FirstOrDefault(c => c.SwiftTypeName.ModuleQualifiedName == named.Name);
        if (classDecl is null || classDecl.IsObjCRooted || classDecl.IsGeneric || classDecl.IsActor
            || classDecl.IsModuleInternal || classDecl.IsSpiProtected
            || !typeDatabase.TryGetTypeRecord(classDecl.SwiftTypeName, out var record))
            return false;
        var name = record.CSharpTypeName.FullyQualifiedName;
        type = new SlotType(named.Name, "global::" + name, "global::System.IntPtr", "nil", name, IsClassRef: true);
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
        return classDecl.SuperclassUsr == null || classDecl.ResolvedSuperclass != null;
    }

    /// <summary>
    /// True when <paramref name="method"/> is a slot a C# subclass's override can take over: a
    /// synchronous, non-throwing, non-generic <c>open</c> instance method, or an accessor of an
    /// <c>open</c> instance property, whose parameters and result are scalars or references to
    /// bound pure-Swift classes of the same module.
    /// </summary>
    /// <remarks>
    /// The one place slot eligibility is decided. Its <c>open</c> fact comes from the ABI
    /// descriptor's <c>isOpen</c> key. Without <paramref name="typeDatabase"/> only scalar slots
    /// are recognised.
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
            || HasDebugParameters(method)
            || HasDefaultArguments(method)
            || OverridesADefaultedDeclaration(method))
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
        return TryResolveSignature(method, isConstructor: false, accessor, typeDatabase);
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
    /// scalar parameters, and designated or inheritable as a convenience initializer.
    /// </summary>
    internal static bool IsBridgeConstructor(MethodDecl init, ClassDecl classDecl)
    {
        if (!init.IsConstructor || init.IsFailable || init.Throws || init.IsAsync || init.IsGeneric
            || init.IsModuleInternal || init.IsSpiProtected || init.IsSimulatorOnly || init.HasVariadicParameter
            || init.IsMainActorIsolated || init.IsActorIsolated || init.IsDisfavoredOverload
            || HasDebugParameters(init)
            || HasDefaultArguments(init))
            return false;
        // A subclass outside the module inherits a convenience initializer only when the class has
        // no designated initializer it cannot see.
        if (init.InitializerKind != SwiftInitializerKind.Designated && classDecl.HasMissingDesignatedInitializers)
            return false;
        return TryResolveSignature(init, isConstructor: true, accessor: null, typeDatabase: null);
    }

    /// <summary>
    /// Whether Swift declares <paramref name="method"/> with a <c>#file</c>-style parameter. The
    /// binding drops those from the signature it projects, which the bridge's override must not.
    /// </summary>
    private static bool HasDebugParameters(MethodDecl method) =>
        method.SignatureBeforeDebugStrip != null
        || method.CSSignature.Skip(1).Any(DefaultParameterOverloadEmitter.IsDebugParameter);

    /// <summary>
    /// Whether a parameter of <paramref name="method"/> has a default. The binding then also
    /// projects shorter overloads that let Swift supply it, and those reach Swift's member through
    /// its dynamic dispatch: on a bridge instance a C# override's <c>base</c> call through one would
    /// come back to the override, and a shorter constructor would allocate the class itself.
    /// </summary>
    private static bool HasDefaultArguments(MethodDecl method) =>
        method.CSSignature.Skip(1).Any(a => a.HasDefaultArg);

    /// <summary>
    /// Whether <paramref name="method"/> overrides a superclass member that has a default: Swift
    /// does not repeat the default on the override, but the C# class still inherits the shorter
    /// overloads the superclass's binding projects, with the same dynamic dispatch.
    /// </summary>
    /// <remarks>
    /// The overridden member is the ancestor declaration with the same name, labels and parameter
    /// types. Where none matches exactly the override may widen a parameter, and every ancestor
    /// member of the same name and labels counts.
    /// </remarks>
    private static bool OverridesADefaultedDeclaration(MethodDecl method)
    {
        if (!method.IsOverride || method.ParentDecl is not ClassDecl classDecl)
            return false;
        var name = method.GetSwiftName();
        var labels = method.CSSignature.Skip(1).Select(SwiftLabel).ToList();
        var types = method.CSSignature.Skip(1).Select(a => a.SwiftTypeSpec.ToString()).ToList();
        var candidates = new List<MethodDecl>();
        for (var ancestor = classDecl.ResolvedSuperclass; ancestor != null; ancestor = ancestor.ResolvedSuperclass)
        {
            candidates.AddRange(ancestor.Methods.Where(m => !m.IsConstructor && m.MethodType == MethodType.Instance
                && m.CSSignature.Count == method.CSSignature.Count && m.GetSwiftName() == name
                && m.CSSignature.Skip(1).Select(SwiftLabel).SequenceEqual(labels)));
        }
        var exact = candidates.Where(m => m.CSSignature.Skip(1).Select(a => a.SwiftTypeSpec.ToString()).SequenceEqual(types)).ToList();
        return (exact.Count > 0 ? exact : candidates).Any(HasDefaultArguments);
    }

    /// <summary>
    /// Resolves and records the slot types of <paramref name="method"/>. A constructor's
    /// parameters are scalars only.
    /// </summary>
    private static bool TryResolveSignature(MethodDecl method, bool isConstructor, PropertyAccessor? accessor, ITypeDatabase? typeDatabase)
    {
        var module = (method.ParentDecl as ClassDecl)?.ModuleDecl ?? method.ModuleDecl;
        var parameters = new List<SlotType>();
        foreach (var arg in method.CSSignature.Skip(1))
        {
            if (arg.IsInOut || arg.IsGeneric || arg.Ownership != ParameterOwnership.Default)
                return false;
            if (!(isConstructor ? TryGetScalar(arg.SwiftTypeSpec, out var type) : TryGetSlotType(arg.SwiftTypeSpec, module, typeDatabase, out type)))
                return false;
            parameters.Add(type);
        }
        SlotType? result = null;
        if (!isConstructor)
        {
            var spec = method.CSSignature[0].SwiftTypeSpec;
            if (!IsVoid(spec))
            {
                if (!TryGetSlotType(spec, module, typeDatabase, out var type))
                    return false;
                result = type;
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
        return $"{OverrideKey(method)}->{(IsVoid(result) ? "()" : ((NamedTypeSpec)result).Name)}";
    }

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
            sb.Append(SwiftLabel(arg)).Append(':').Append(((NamedTypeSpec)arg.SwiftTypeSpec).Name).Append(',');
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

    internal static string InitKey(MethodDecl init)
    {
        var sb = new StringBuilder("init(");
        foreach (var arg in init.CSSignature.Skip(1))
            sb.Append(SwiftLabel(arg)).Append(':').Append(((NamedTypeSpec)arg.SwiftTypeSpec).Name).Append(',');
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
    internal static bool TryRewriteCall(
        MethodEnvironment env, string statement, ModuleEmissionContext? emissionContext,
        bool emittingInitFactory, out IReadOnlyList<string> lines)
    {
        lines = Array.Empty<string>();
        var method = env.MethodDecl;
        if (emissionContext is null || emissionContext.IsImplicitFallback || emittingInitFactory
            || env.PInvokeHelperContext != null
            || env.ParentDecl is not ClassDecl classDecl || !IsBridgeEligible(classDecl)
            || WrapperValidation.GetCallingConvention(method) != PInvokeCallingConvention.Cdecl)
            return false;

        // Only the member's own projection: a default-argument overload of it forwards plainly.
        if (!IsDeclaredMember(method, classDecl))
            return false;
        var isConstructor = method.IsConstructor;
        if (isConstructor ? !IsBridgeConstructor(method, classDecl) : !IsSwiftOverridable(method, env.TypeDatabase))
            return false;
        // An accessor's C# backing method is the property's name with a _Get or _Set suffix.
        if (GetSignature(method).Accessor is { } accessor
            && !env.CSharpMethodName.EndsWith(accessor.IsSetter ? "_Set" : "_Get", StringComparison.Ordinal))
            return false;

        if (!TrySplitCall(statement, out var prefix, out var callee, out var args, out var suffix))
            return false;

        var swiftParamCount = method.CSSignature.Count - 1;
        string replacement;
        if (isConstructor)
        {
            if (args.Count != swiftParamCount)
                return false;
            var call = $"{callee}({string.Join(", ", args)})";
            var bridged = $"{InitMethodName(method)}({string.Join(", ", args)})";
            replacement = $"({MaskLocal} == 0 ? {call} : {bridged})";
            lines = new[]
            {
                $"var {MaskLocal} = __SBOverrideBegin(this);",
                prefix + replacement + suffix,
            };
        }
        else
        {
            if (args.Count != swiftParamCount + 1 || !args[^1].Contains("DangerousGetHandle()", StringComparison.Ordinal))
                return false;
            var call = $"{callee}({string.Join(", ", args)})";
            var bridged = $"{SuperMethodName(method)}({string.Join(", ", args)})";
            var isVoid = IsVoid(method.CSSignature[0].SwiftTypeSpec);
            if (isVoid)
            {
                if (prefix.Trim().Length != 0 || suffix.Trim() != ";")
                    return false;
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

        emissionContext.RecordClassOverrideHook(new ClassOverrideHook(classDecl, method, env.CSharpMethodName));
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
