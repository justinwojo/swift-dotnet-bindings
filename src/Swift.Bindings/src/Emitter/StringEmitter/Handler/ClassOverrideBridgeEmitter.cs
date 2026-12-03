// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

namespace BindingsGeneration;

/// <summary>
/// Emits, at the end of a module, the Swift bridge subclasses and the C# dispatch members for the
/// override hooks <see cref="ClassOverrideBridge"/> recorded while the classes were emitted.
/// </summary>
/// <remarks>
/// <para>
/// Emitting from recorded hooks at the end keeps the result independent of class emission order:
/// a bridge overrides the slots of its whole superclass chain, which are only all known once every
/// class has been emitted. The C# half goes into a further <c>partial</c> declaration of each
/// class, so the hooked constructors and methods name its members without qualification.
/// </para>
/// <para>
/// Per class X with a hooked constructor, the wrapper gets <c>__SBOverride_X</c>, a <c>final</c>
/// subclass of X that inherits X's initializers and overrides each dispatched slot of X's chain:
/// when the instance is active and its C# subclass overrides the slot, the slot calls the C#
/// receiver with the instance (borrowed), its registration id and the arguments; otherwise it runs
/// <c>super</c>. Per class E with hooked methods, an <c>SBW_…_OverrideSuper_…</c> export per slot
/// runs Swift's implementation on a bridge instance of E or a descendant, through a protocol every
/// such bridge conforms to.
/// </para>
/// </remarks>
internal static class ClassOverrideBridgeEmitter
{
    /// <summary>Most slots one bridge dispatches: the activation mask is one 64-bit word.</summary>
    internal const int MaxSlots = 64;

    private sealed record Slot(ClassDecl Declaring, MethodDecl Method, string CSharpName);

    private sealed class ClassPlan
    {
        public required ClassDecl Class { get; init; }
        public List<(MethodDecl Method, string CSharpName)> MethodHooks { get; } = new();
        public List<MethodDecl> ConstructorHooks { get; } = new();
        public List<Slot> BridgeSlots { get; } = new();
        public List<ClassDecl> SuperProtocols { get; } = new();

        /// <summary>The hooked members whose rewritten call reaches a copy of their forward wrapper.</summary>
        public Dictionary<MethodDecl, ClassOverrideExport> Exports { get; } = new(ReferenceEqualityComparer.Instance);

        public bool HasBridge => ConstructorHooks.Count > 0 && BridgeSlots.Count > 0;
    }

    /// <summary>Emits the Swift and C# halves for every class this module hooked.</summary>
    internal static void EmitForModule(
        CSharpWriter csWriter, SwiftWriter swiftWriter, ModuleDecl moduleDecl,
        ITypeDatabase typeDatabase, ModuleEmissionContext emissionContext)
    {
        var plans = BuildPlans(emissionContext.ClassOverrideHooks, typeDatabase);
        if (plans.Count == 0)
            return;

        var library = PInvokeEmitHelper.ResolveWrapperLibrary(typeDatabase);
        var module = moduleDecl.Name;
        var anyBridge = plans.Values.Any(p => p.HasBridge);

        if (anyBridge)
            EmitSwiftModuleSupport(swiftWriter, module);
        foreach (var plan in plans.Values)
            EmitSwiftSuperSupport(swiftWriter, plan, module);
        foreach (var plan in plans.Values.Where(p => p.HasBridge))
            EmitSwiftBridge(swiftWriter, plan, plans, module);

        foreach (var plan in plans.Values)
        {
            using var scope = csWriter.BeginFragment(FragmentOwners.ForDeclId(ClassOverrideBridge.BridgeUnit(plan.Class)));
            EmitCSharpPart(csWriter, plan, plans, typeDatabase, library, module, emissionContext.NativeIntConstructorForwarders);
        }
    }

    /// <summary>
    /// Opens the Swift fragment of a recovery unit of the bridge: a class's bridge
    /// (<see cref="ClassOverrideBridge.BridgeUnit"/>) or one slot (<see cref="ClassOverrideBridge.SlotUnit"/>).
    /// A wrapper that fails to compile in it withdraws that unit alone on the next attempt, and the
    /// members it dispatched bind forward-only.
    /// </summary>
    private static BufferedSourceWriter.FragmentScope Owned(SwiftWriter w, DeclId unit) =>
        w.BeginFragment(FragmentOwners.ForDeclId(unit, ArtifactRole.SwiftWrapper));

    private static Dictionary<ClassDecl, ClassPlan> BuildPlans(IReadOnlyList<ClassOverrideHook> hooks, ITypeDatabase typeDatabase)
    {
        var plans = new Dictionary<ClassDecl, ClassPlan>(ReferenceEqualityComparer.Instance);
        var seen = new HashSet<MethodDecl>(ReferenceEqualityComparer.Instance);
        foreach (var hook in hooks)
        {
            // A render the verify-recover loop discarded can leave a hook for a member that was
            // not emitted in the end. A constructor's shorter projection is emitted with the
            // initializer it trims, which carries the flag for both.
            var emitted = hook.Method.IsConstructor ? hook.Method.DefaultArgumentsOmittedFrom ?? hook.Method : hook.Method;
            if (!emitted.WasEmitted || !seen.Add(hook.Method))
                continue;
            // Resolves (again) the slot types the emission below reads.
            var resolved = hook.Method.IsConstructor
                ? ClassOverrideBridge.IsBridgeConstructor(hook.Method, hook.Class, typeDatabase)
                : ClassOverrideBridge.IsSwiftOverridable(hook.Method, typeDatabase);
            if (!resolved)
                continue;
            if (!plans.TryGetValue(hook.Class, out var plan))
                plans[hook.Class] = plan = new ClassPlan { Class = hook.Class };
            if (hook.Export != null)
                plan.Exports[hook.Method] = hook.Export;
            if (hook.Method.IsConstructor)
                plan.ConstructorHooks.Add(hook.Method);
            else
                plan.MethodHooks.Add((hook.Method, hook.CSharpName));
        }

        foreach (var plan in plans.Values)
        {
            // Every class of the chain whose methods route base calls to a Swift super export.
            for (ClassDecl? c = plan.Class; c != null; c = c.ResolvedSuperclass)
            {
                if (plans.TryGetValue(c, out var ancestor) && ancestor.MethodHooks.Count > 0)
                    plan.SuperProtocols.Add(c);
            }

            if (plan.ConstructorHooks.Count == 0)
                continue;

            // Slots, most-derived declaration first, keyed by the member they override so a
            // covariant override replaces its base's slot. A slot some class below its hooked
            // declaration redeclares without a hook stays undispatched: that class's C# method
            // forwards through Swift's dynamic dispatch, so a base call from an override would
            // land back in the bridge.
            var taken = new HashSet<string>(StringComparer.Ordinal);
            var unhookedBelow = new HashSet<string>(StringComparer.Ordinal);
            for (ClassDecl? c = plan.Class; c != null; c = c.ResolvedSuperclass)
            {
                var hooked = plans.TryGetValue(c, out var cp)
                    ? cp.MethodHooks
                    : new List<(MethodDecl Method, string CSharpName)>();
                var hookedKeys = new HashSet<string>(StringComparer.Ordinal);
                foreach (var (method, csName) in hooked)
                {
                    var key = ClassOverrideBridge.OverrideKey(method);
                    hookedKeys.Add(key);
                    if (taken.Contains(key) || unhookedBelow.Contains(key) || unhookedBelow.Contains(NameKey(method)))
                        continue;
                    taken.Add(key);
                    if (plan.BridgeSlots.Count < MaxSlots)
                        plan.BridgeSlots.Add(new Slot(c, method, csName));
                }
                // A class property's override is marked on the property, not on its accessors.
                var members = c.Methods.Select(m => (Method: m, IsOverride: m.IsOverride))
                    .Concat(c.Properties.Where(p => !p.IsStatic)
                        .SelectMany(p => p.Accessors.Select(a => (Method: a.Method, IsOverride: p.IsOverride || a.Method.IsOverride))));
                foreach (var (method, isOverride) in members)
                {
                    if (method.IsConstructor || method.MethodType != MethodType.Instance)
                        continue;
                    // Only an override redeclares an inherited slot. A new member whose key
                    // matches one (an async or inout overload, or one differing only in its result)
                    // is a member of its own, and the inherited slot stays reachable.
                    var key = isOverride ? TryOverrideKey(method) : null;
                    if (key != null && !hookedKeys.Contains(key))
                        unhookedBelow.Add(key);
                    // An override can also widen a parameter's type (to an Optional or a
                    // superclass, say). An override no ancestor declares exactly, result
                    // included, may be such a widening, so it hides every inherited slot of its
                    // name and labels, hooked or not: the bridge cannot override the member it
                    // replaced a second time. One that matches an ancestor's overload exactly
                    // overrides only that overload.
                    if (isOverride && !DeclaredAbove(c, ExactKey(method)))
                        unhookedBelow.Add(NameKey(method));
                }
            }

            // Swift overrides a property as a whole: an accessor slot whose property has an
            // accessor without a slot stays undispatched, and so does its sibling.
            var accessorSlots = plan.BridgeSlots.Where(slot => Accessor(slot.Method) != null).ToList();
            foreach (var slot in accessorSlots)
            {
                var property = Accessor(slot.Method)!.Property;
                if (!property.Accessors.All(a => accessorSlots.Any(other => ReferenceEquals(other.Method, a.Method))))
                    plan.BridgeSlots.Remove(slot);
            }
        }
        return plans;
    }

    private static ClassOverrideBridge.PropertyAccessor? Accessor(MethodDecl method) =>
        ClassOverrideBridge.GetSignature(method).Accessor;

    /// <summary>A member's name and argument labels, without their types.</summary>
    private static string NameKey(MethodDecl method)
    {
        var accessor = method.IsAccessor || method.IsSynthesizedAccessor
            ? (method.Name.EndsWith("_Set", StringComparison.Ordinal) ? "set:" : "get:")
            : string.Empty;
        return $"{accessor}{method.GetSwiftName()}({string.Concat(method.CSSignature.Skip(1).Select(a => ClassOverrideBridge.SwiftLabel(a) + ":"))})";
    }

    /// <summary>
    /// <paramref name="method"/>'s name, labels, full parameter types and result type, generic
    /// arguments included: the overload of a class chain it overrides when its signature matches
    /// exactly. Swift also overloads on the result, so a parameter match alone names no overload.
    /// </summary>
    private static string ExactKey(MethodDecl method)
    {
        var accessor = method.IsAccessor || method.IsSynthesizedAccessor
            ? (method.Name.EndsWith("_Set", StringComparison.Ordinal) ? "set:" : "get:")
            : string.Empty;
        return $"{accessor}{method.GetSwiftName()}({string.Concat(method.CSSignature.Skip(1).Select(a => ClassOverrideBridge.SwiftLabel(a) + ":" + a.SwiftTypeSpec + ","))})->{method.CSSignature[0].SwiftTypeSpec}";
    }

    /// <summary>Whether a superclass of <paramref name="c"/> declares an instance member of <paramref name="exactKey"/>.</summary>
    private static bool DeclaredAbove(ClassDecl c, string exactKey)
    {
        for (var ancestor = c.ResolvedSuperclass; ancestor != null; ancestor = ancestor.ResolvedSuperclass)
        {
            var members = ancestor.Methods
                .Concat(ancestor.Properties.Where(p => !p.IsStatic).SelectMany(p => p.Accessors.Select(a => a.Method)));
            if (members.Any(m => !m.IsConstructor && m.MethodType == MethodType.Instance
                    && m.CSSignature.Count > 0 && ExactKey(m) == exactKey))
                return true;
        }
        return false;
    }

    /// <summary>The override key of any instance method whose shape could name a slot, else null.</summary>
    private static string? TryOverrideKey(MethodDecl method)
    {
        if (method.CSSignature.Count == 0)
            return null;
        foreach (var arg in method.CSSignature.Skip(1))
        {
            if (arg.SwiftTypeSpec is not NamedTypeSpec)
                return null;
        }
        return ClassOverrideBridge.OverrideKey(method);
    }

    // ==================== Swift ====================

    private static string BridgeProtocol(string module) => $"__SBOverrideBridge_{module}";
    private static string StateClass(string module) => $"__SBOverrideState_{module}";
    private static string SuperProtocol(ClassDecl c) => ClassOverrideBridge.SuperProtocol(c);
    private static string SuperRequirement(ClassDecl c, MethodDecl m) => ClassOverrideBridge.SuperRequirement(c, m);
    private static string BridgeClass(ClassDecl c) => ClassOverrideBridge.BridgeClass(c);
    private static string TakeStringFunction(string module) => $"__sbOverrideTakeString_{module}";
    private static string TableVar(ClassDecl c) => $"__sbOverrideTable_{ClassOverrideBridge.ClassKey(c)}";
    private static string InstallEntryPoint(ClassDecl c, string module) => $"SBW_{module}_OverrideInstall_{ClassOverrideBridge.ClassKey(c)}";
    private static string ActivateEntryPoint(string module) => $"SBW_{module}_OverrideActivate";
    private static string DeactivateEntryPoint(string module) => $"SBW_{module}_OverrideDeactivate";
    private static string CurrentIdEntryPoint(string module) => $"SBW_{module}_OverrideCurrentId";

    private static IEnumerable<(ArgumentDecl Arg, ClassOverrideBridge.SlotType Shape, int Index)> Params(MethodDecl method)
    {
        var types = ClassOverrideBridge.GetSignature(method).Parameters;
        var i = 0;
        foreach (var arg in method.CSSignature.Skip(1))
        {
            yield return (arg, types[i], i);
            i++;
        }
    }

    private static ClassOverrideBridge.SlotType? Result(MethodDecl method) =>
        ClassOverrideBridge.GetSignature(method).Result;

    /// <summary>A C# function's value as Swift receives it: a class reference from its object pointer.</summary>
    private static string SwiftFromC(ClassOverrideBridge.SlotType type, string value) =>
        !type.IsClassRef ? value
        : type.IsOptional ? $"{value}.map {{ Swift.Unmanaged<{type.BaseSwiftType}>.fromOpaque($0).takeUnretainedValue() }}"
        : $"Swift.Unmanaged<{type.SwiftType}>.fromOpaque({value}).takeUnretainedValue()";

    /// <summary><c>_ p0: T0, …</c> for an export C# calls: class references as object pointers.</summary>
    private static IEnumerable<string> SwiftCParams(MethodDecl method) =>
        Params(method).Select(p => $"_ p{p.Index}: {p.Shape.SwiftCType}");

    /// <summary>Swift's name for the property an accessor slot belongs to.</summary>
    private static string SwiftPropertyName(ClassOverrideBridge.PropertyAccessor accessor) =>
        NameProvider.EscapeSwiftKeyword(accessor.Property.GetSwiftName());

    /// <summary>
    /// Swift's implementation of a slot on <c>super</c>, given its arguments: a method call, a
    /// property read, or a property write.
    /// </summary>
    private static string SwiftSuperCall(MethodDecl method, string args)
    {
        if (Accessor(method) is { } accessor)
            return accessor.IsSetter
                ? $"super.{SwiftPropertyName(accessor)} = {args}"
                : $"super.{SwiftPropertyName(accessor)}";
        return $"super.{SwiftMemberName(method)}({args})";
    }

    /// <summary><c>label p0: T0, …</c> for a Swift declaration.</summary>
    private static string SwiftDeclParams(MethodDecl method) =>
        string.Join(", ", Params(method).Select(p => $"{ClassOverrideBridge.SwiftLabel(p.Arg)} p{p.Index}: {p.Shape.SwiftType}"));

    /// <summary><c>_ p0: T0, …</c> for one of the bridge's own functions, which callers name by position.</summary>
    private static string SwiftUnlabeledParams(MethodDecl method) =>
        string.Join(", ", Params(method).Select(p => $"_ p{p.Index}: {p.Shape.SwiftType}"));

    /// <summary>
    /// The parameters of a slot's <c>super</c> requirement: a method's labeled as the method's are, so
    /// the copy of its forward wrapper calls the requirement with the arguments it passes the method;
    /// an accessor's by position.
    /// </summary>
    private static string SwiftRequirementParams(MethodDecl method) =>
        Accessor(method) != null ? SwiftUnlabeledParams(method) : SwiftDeclParams(method);

    /// <summary>A call of a slot's <c>super</c> requirement, each argument the value <paramref name="value"/> gives.</summary>
    private static string SwiftRequirementCallArgs(MethodDecl method, Func<(ArgumentDecl Arg, ClassOverrideBridge.SlotType Shape, int Index), string> value) =>
        string.Join(", ", Params(method).Select(p =>
            (Accessor(method) != null ? string.Empty : CdeclParamMapper.BuildSwiftCallArgLabel(p.Arg)) + value(p)));

    /// <summary><c>label: p0, …</c> for a Swift call.</summary>
    private static string SwiftCallArgs(MethodDecl method) =>
        string.Join(", ", Params(method).Select(p => $"{CdeclParamMapper.BuildSwiftCallArgLabel(p.Arg)}p{p.Index}"));

    private static string SwiftReturnClause(MethodDecl method) =>
        Result(method) is { } r ? $" -> {r.SwiftType}" : string.Empty;

    private static string SwiftCReturnClause(MethodDecl method) =>
        Result(method) is { } r ? $" -> {r.SwiftCType}" : string.Empty;

    private static string SwiftMemberName(MethodDecl method) => NameProvider.EscapeSwiftKeyword(method.GetSwiftName());

    private static void EmitAvailability(SwiftWriter w, IReadOnlyList<AvailabilityAnnotation>? member, BaseDecl? parent) =>
        WrapperEmitterHelpers.EmitSwiftAvailability(w, WrapperEmitterHelpers.MergeAvailability(member, parent));

    private static void EmitSwiftModuleSupport(SwiftWriter w, string module)
    {
        var proto = BridgeProtocol(module);
        w.WriteLine();
        w.WriteLine("// C# override dispatch: the registration id and per-slot mask a bridge instance carries.");
        w.WriteLine($"protocol {proto}: Swift.AnyObject {{");
        w.WriteLine("    func __sbOverrideSetState(_ id: Swift.Int64, _ mask: Swift.UInt64)");
        w.WriteLine("    func __sbOverrideState() -> (id: Swift.Int64, mask: Swift.UInt64)");
        w.WriteLine("}");
        w.WriteLine();
        // C# writes the state while Swift threads may be calling slots, so a lock guards it. The
        // lock's own allocation keeps it at a fixed address, as os_unfair_lock requires. The bridge
        // holds this object as a stored property, which Swift destroys only after every
        // superclass deinit has run, so a slot a superclass deinit reaches still finds the lock.
        w.WriteLine($"final class {StateClass(module)} {{");
        w.Indent++;
        w.WriteLine("// Inactive until the C# constructor activates it: every slot runs Swift's implementation.");
        w.WriteLine("private var id: Swift.Int64 = 0");
        w.WriteLine("private var mask: Swift.UInt64 = 0");
        w.WriteLine("private let lock: Swift.UnsafeMutablePointer<os_unfair_lock>");
        w.WriteLine();
        w.WriteLine("init() {");
        w.WriteLine("    lock = Swift.UnsafeMutablePointer<os_unfair_lock>.allocate(capacity: 1)");
        w.WriteLine("    lock.initialize(to: os_unfair_lock())");
        w.WriteLine("}");
        w.WriteLine();
        w.WriteLine("deinit {");
        w.WriteLine("    lock.deinitialize(count: 1)");
        w.WriteLine("    lock.deallocate()");
        w.WriteLine("}");
        w.WriteLine();
        w.WriteLine("func set(_ id: Swift.Int64, _ mask: Swift.UInt64) {");
        w.WriteLine("    os_unfair_lock_lock(lock)");
        w.WriteLine("    self.mask = mask");
        w.WriteLine("    self.id = id");
        w.WriteLine("    os_unfair_lock_unlock(lock)");
        w.WriteLine("}");
        w.WriteLine();
        w.WriteLine("func get() -> (id: Swift.Int64, mask: Swift.UInt64) {");
        w.WriteLine("    os_unfair_lock_lock(lock)");
        w.WriteLine("    defer { os_unfair_lock_unlock(lock) }");
        w.WriteLine("    return (id, mask)");
        w.WriteLine("}");
        w.Indent--;
        w.WriteLine("}");
        w.WriteLine();
        w.WriteLine($"@_cdecl(\"{ActivateEntryPoint(module)}\")");
        w.WriteLine($"public func {ActivateEntryPoint(module)}(_ selfPtr: Swift.UnsafeMutableRawPointer, _ id: Swift.Int64, _ mask: Swift.UInt64) {{");
        w.WriteLine($"    (Swift.Unmanaged<Swift.AnyObject>.fromOpaque(selfPtr).takeUnretainedValue() as! {proto}).__sbOverrideSetState(id, mask)");
        w.WriteLine("}");
        w.WriteLine();
        w.WriteLine($"@_cdecl(\"{DeactivateEntryPoint(module)}\")");
        w.WriteLine($"public func {DeactivateEntryPoint(module)}(_ selfPtr: Swift.UnsafeMutableRawPointer) {{");
        w.WriteLine($"    (Swift.Unmanaged<Swift.AnyObject>.fromOpaque(selfPtr).takeUnretainedValue() as! {proto}).__sbOverrideSetState(0, 0)");
        w.WriteLine("}");
        w.WriteLine();
        w.WriteLine($"@_cdecl(\"{CurrentIdEntryPoint(module)}\")");
        w.WriteLine($"public func {CurrentIdEntryPoint(module)}(_ selfPtr: Swift.UnsafeMutableRawPointer) -> Swift.Int64 {{");
        w.WriteLine($"    (Swift.Unmanaged<Swift.AnyObject>.fromOpaque(selfPtr).takeUnretainedValue() as? {proto})?.__sbOverrideState().id ?? 0");
        w.WriteLine("}");
        w.WriteLine();
        // A C# override's String result arrives as UTF-8 the receiver allocated with malloc, null
        // when it is empty; the slot takes it over.
        w.WriteLine($"func {TakeStringFunction(module)}(_ bytes: Swift.UnsafeMutableRawPointer?, _ count: Swift.Int) -> Swift.String {{");
        w.WriteLine("    guard let bytes else { return \"\" }");
        w.WriteLine("    defer { free(bytes) }");
        w.WriteLine("    return Swift.String(decoding: Swift.UnsafeRawBufferPointer(start: bytes, count: count), as: Swift.UTF8.self)");
        w.WriteLine("}");
    }

    private static void EmitSwiftSuperSupport(SwiftWriter w, ClassPlan plan, string module)
    {
        if (plan.MethodHooks.Count == 0)
            return;
        var c = plan.Class;
        var proto = SuperProtocol(c);
        using (Owned(w, ClassOverrideBridge.BridgeUnit(c)))
        {
            w.WriteLine();
            EmitAvailability(w, c.AvailabilityAnnotations, c.ParentDecl);
            w.WriteLine($"protocol {proto}: Swift.AnyObject {{");
            foreach (var (method, _) in plan.MethodHooks)
            {
                using var slot = Owned(w, ClassOverrideBridge.SlotUnit(method));
                w.Write("    ");
                EmitAvailabilityInline(w, method.AvailabilityAnnotations);
                w.WriteLine($"func {SuperRequirement(c, method)}({SwiftRequirementParams(method)}){SwiftReturnClause(method)}");
            }
            w.WriteLine("}");
        }

        foreach (var (method, _) in plan.MethodHooks)
        {
            using var slot = Owned(w, ClassOverrideBridge.SlotUnit(method));
            if (plan.Exports.TryGetValue(method, out var export))
            {
                WriteSwiftText(w, export.SwiftText);
                continue;
            }
            var entry = ClassOverrideBridge.SuperEntryPoint(c, method);
            var parameters = SwiftCParams(method).Append("_ selfPtr: Swift.UnsafeMutableRawPointer");
            var args = SwiftRequirementCallArgs(method, p => SwiftFromC(p.Shape, $"p{p.Index}"));
            var call = $"(Swift.Unmanaged<Swift.AnyObject>.fromOpaque(selfPtr).takeUnretainedValue() as! {proto}).{SuperRequirement(c, method)}({args})";
            w.WriteLine();
            EmitAvailability(w, method.AvailabilityAnnotations, c);
            w.WriteLine($"@_cdecl(\"{entry}\")");
            w.WriteLine($"public func {entry}({string.Join(", ", parameters)}){SwiftCReturnClause(method)} {{");
            // A class result goes back +1, as the forward call's own result does.
            w.WriteLine(Result(method) is { IsClassRef: true }
                ? $"    Swift.Unmanaged.passRetained({call}).toOpaque()"
                : $"    {call}");
            w.WriteLine("}");
        }
    }

    /// <summary>Writes a copy of a forward wrapper, rendered earlier, line by line at the writer's indent.</summary>
    private static void WriteSwiftText(SwiftWriter w, string text)
    {
        foreach (var line in text.TrimEnd().Split('\n'))
            w.WriteLine(line.TrimEnd('\r'));
    }

    private static void EmitAvailabilityInline(SwiftWriter w, IReadOnlyList<AvailabilityAnnotation>? annotations)
    {
        foreach (var key in WrapperEmitterHelpers.CollectStrictestAvailabilityKeys(annotations))
            w.Write($"@available({key}, *) ");
    }

    private static void EmitSwiftBridge(SwiftWriter w, ClassPlan plan, Dictionary<ClassDecl, ClassPlan> plans, string module)
    {
        var c = plan.Class;
        var bridge = BridgeClass(c);
        var table = TableVar(c);
        var conformances = new List<string> { c.SwiftTypeName.ModuleQualifiedName, BridgeProtocol(module) };
        conformances.AddRange(plan.SuperProtocols.Select(SuperProtocol));

        using var bridgeScope = Owned(w, ClassOverrideBridge.BridgeUnit(c));
        w.WriteLine();
        w.WriteLine($"nonisolated(unsafe) private var {table}: Swift.UnsafeMutablePointer<Swift.UnsafeRawPointer?>? = nil");
        w.WriteLine();
        EmitAvailability(w, c.AvailabilityAnnotations, c.ParentDecl);
        w.WriteLine($"final class {bridge}: {string.Join(", ", conformances)} {{");
        w.Indent++;
        w.WriteLine($"private let __sbOverrideBox = {StateClass(module)}()");
        w.WriteLine();
        w.WriteLine("func __sbOverrideSetState(_ id: Swift.Int64, _ mask: Swift.UInt64) { __sbOverrideBox.set(id, mask) }");
        w.WriteLine();
        w.WriteLine("func __sbOverrideState() -> (id: Swift.Int64, mask: Swift.UInt64) { __sbOverrideBox.get() }");
        // The C# handle holds a reference until Dispose, which ends dispatch first, or until the
        // C# object is finalized, which leaves it on. Either way no C# object is left to call by
        // the time Swift deinitializes the instance: this runs before every superclass
        // deinitializer, so a hook one of them calls runs Swift's implementation.
        w.WriteLine();
        w.WriteLine("deinit { __sbOverrideBox.set(0, 0) }");

        for (var j = 0; j < plan.BridgeSlots.Count; j++)
        {
            var m = plan.BridgeSlots[j].Method;
            if (Accessor(m) is { } accessor)
            {
                // A property's accessors are one override, written once at its getter.
                if (accessor.IsSetter)
                    continue;
                var setter = plan.BridgeSlots.FindIndex(slot => Accessor(slot.Method) is { IsSetter: true } a && ReferenceEquals(a.Property, accessor.Property));
                var type = Result(m)!;
                using var propertySlot = Owned(w, ClassOverrideBridge.SlotUnit(m));
                w.WriteLine();
                EmitAvailability(w, m.AvailabilityAnnotations, null);
                w.WriteLine($"override var {SwiftPropertyName(accessor)}: {type.SwiftType} {{");
                w.Indent++;
                w.WriteLine("get {");
                w.Indent++;
                EmitSlotBody(w, m, j, table, module);
                w.Indent--;
                w.WriteLine("}");
                if (setter >= 0)
                {
                    w.WriteLine("set {");
                    w.Indent++;
                    w.WriteLine("let p0 = newValue");
                    EmitSlotBody(w, plan.BridgeSlots[setter].Method, setter, table, module);
                    w.Indent--;
                    w.WriteLine("}");
                }
                w.Indent--;
                w.WriteLine("}");
                continue;
            }

            using var methodSlot = Owned(w, ClassOverrideBridge.SlotUnit(m));
            w.WriteLine();
            EmitAvailability(w, m.AvailabilityAnnotations, null);
            w.WriteLine($"override func {SwiftMemberName(m)}({SwiftDeclParams(m)}){SwiftReturnClause(m)} {{");
            w.Indent++;
            EmitSlotBody(w, m, j, table, module);
            w.Indent--;
            w.WriteLine("}");
        }

        foreach (var declaring in plan.SuperProtocols)
        {
            foreach (var (m, _) in plans[declaring].MethodHooks)
            {
                using var superSlot = Owned(w, ClassOverrideBridge.SlotUnit(m));
                w.WriteLine();
                EmitAvailability(w, m.AvailabilityAnnotations, null);
                w.WriteLine($"func {SuperRequirement(declaring, m)}({SwiftRequirementParams(m)}){SwiftReturnClause(m)} {{");
                w.WriteLine($"    {(Result(m) != null ? "return " : string.Empty)}{SwiftSuperCall(m, Accessor(m) != null ? "p0" : SwiftCallArgs(m))}");
                w.WriteLine("}");
            }
        }
        w.Indent--;
        w.WriteLine("}");

        w.WriteLine();
        EmitAvailability(w, c.AvailabilityAnnotations, c.ParentDecl);
        w.WriteLine($"@_cdecl(\"{InstallEntryPoint(c, module)}\")");
        w.WriteLine($"public func {InstallEntryPoint(c, module)}(_ table: Swift.UnsafeRawPointer, _ count: Swift.Int) {{");
        w.WriteLine("    let copy = Swift.UnsafeMutablePointer<Swift.UnsafeRawPointer?>.allocate(capacity: count)");
        w.WriteLine("    copy.initialize(from: table.assumingMemoryBound(to: Swift.Optional<Swift.UnsafeRawPointer>.self), count: count)");
        w.WriteLine($"    {table} = copy");
        w.WriteLine("}");

        foreach (var init in plan.ConstructorHooks)
        {
            if (plan.Exports.TryGetValue(init, out var export))
            {
                WriteSwiftText(w, export.SwiftText);
                continue;
            }
            var entry = ClassOverrideBridge.InitEntryPoint(c, init);
            var parameters = string.Join(", ", Params(init).Select(p => $"_ p{p.Index}: {p.Shape.SwiftType}"));
            w.WriteLine();
            EmitAvailability(w, init.AvailabilityAnnotations, c);
            w.WriteLine($"@_cdecl(\"{entry}\")");
            w.WriteLine($"public func {entry}({parameters}) -> Swift.UnsafeMutableRawPointer {{");
            w.WriteLine($"    Swift.Unmanaged.passRetained({bridge}({SwiftCallArgs(init)})).toOpaque()");
            w.WriteLine("}");
        }
    }

    /// <summary>
    /// One slot's body: calls the C# receiver when the instance is active and its C# subclass
    /// overrides the slot, and Swift's implementation otherwise. The parameters are in scope as
    /// <c>p0</c>, <c>p1</c>, …
    /// </summary>
    private static void EmitSlotBody(SwiftWriter w, MethodDecl m, int j, string table, string module)
    {
        var result = Result(m);
        var fnParams = new List<string> { "Swift.UnsafeMutableRawPointer", "Swift.Int64" };
        // A class argument goes borrowed: the slot's own parameter keeps it alive for the call. A
        // String goes as UTF-8 bytes and their count, borrowed for the call too.
        var callArgs = new List<string> { "Swift.Unmanaged.passUnretained(self).toOpaque()", "__state.id" };
        var preamble = new List<string>();
        foreach (var (_, shape, i) in Params(m))
        {
            var p = $"p{i}";
            switch (shape.Kind)
            {
                case ClassOverrideBridge.SlotKind.String:
                    fnParams.Add("Swift.UnsafePointer<Swift.UInt8>?");
                    fnParams.Add("Swift.Int");
                    preamble.Add(shape.IsOptional
                        ? $"let __u{i} = Swift.Array(({p} ?? \"\").utf8)"
                        : $"let __u{i} = Swift.Array({p}.utf8)");
                    callArgs.Add($"__u{i}");
                    callArgs.Add(shape.IsOptional ? $"{p} == nil ? -1 : __u{i}.count" : $"__u{i}.count");
                    break;
                case ClassOverrideBridge.SlotKind.Class:
                    fnParams.Add(shape.IsOptional ? "Swift.UnsafeMutableRawPointer?" : "Swift.UnsafeMutableRawPointer");
                    callArgs.Add(shape.IsOptional
                        ? $"{p}.map {{ Swift.Unmanaged.passUnretained($0).toOpaque() }}"
                        : $"Swift.Unmanaged.passUnretained({p}).toOpaque()");
                    break;
                default:
                    fnParams.Add(shape.BaseSwiftType);
                    if (shape.IsOptional)
                    {
                        fnParams.Add("Swift.UInt8");
                        callArgs.Add($"{p} ?? {shape.ScalarZero}");
                        callArgs.Add($"{p} == nil ? 0 : 1");
                    }
                    else
                    {
                        callArgs.Add(p);
                    }
                    break;
            }
        }

        // The receiver writes the result through pointers: a class reference +1, a String as UTF-8
        // bytes it allocated, an optional scalar with a has-value flag beside it.
        string? resultDecl = null;
        string? resultValue = null;
        switch (result)
        {
            case { Kind: ClassOverrideBridge.SlotKind.Class } cr:
                fnParams.Add("Swift.UnsafeMutablePointer<Swift.UnsafeMutableRawPointer?>");
                callArgs.Add("&__r");
                resultDecl = "var __r: Swift.UnsafeMutableRawPointer? = nil";
                resultValue = cr.IsOptional
                    ? $"__r.map {{ Swift.Unmanaged<{cr.BaseSwiftType}>.fromOpaque($0).takeRetainedValue() }}"
                    : null;
                break;
            case { Kind: ClassOverrideBridge.SlotKind.String } sr:
                fnParams.Add("Swift.UnsafeMutablePointer<Swift.UnsafeMutableRawPointer?>");
                fnParams.Add("Swift.UnsafeMutablePointer<Swift.Int>");
                callArgs.Add("&__r");
                callArgs.Add("&__rn");
                resultDecl = "var __r: Swift.UnsafeMutableRawPointer? = nil; var __rn: Swift.Int = 0";
                resultValue = sr.IsOptional
                    ? $"__rn < 0 ? nil : {TakeStringFunction(module)}(__r, __rn)"
                    : $"{TakeStringFunction(module)}(__r, __rn)";
                break;
            case { } rr:
                fnParams.Add($"Swift.UnsafeMutablePointer<{rr.BaseSwiftType}>");
                callArgs.Add("&__r");
                if (rr.IsOptional)
                {
                    fnParams.Add("Swift.UnsafeMutablePointer<Swift.UInt8>");
                    callArgs.Add("&__rh");
                    resultDecl = $"var __r: {rr.BaseSwiftType} = {rr.ScalarZero}; var __rh: Swift.UInt8 = 0";
                    resultValue = "__rh != 0 ? __r : nil";
                }
                else
                {
                    resultDecl = $"var __r: {rr.BaseSwiftType} = {rr.ScalarZero}";
                    resultValue = "__r";
                }
                break;
        }
        var fnType = $"@convention(c) ({string.Join(", ", fnParams)}) -> Swift.Int32";
        var call = $"__fn({string.Join(", ", callArgs)})";

        // The table is read after the state: the lock orders it after the C# install.
        w.WriteLine("let __state = __sbOverrideState()");
        w.WriteLine($"if __state.id != 0, __state.mask & (1 << {j}) != 0, let __t = {table}, let __p = __t[{j}] {{");
        w.Indent++;
        w.WriteLine($"let __fn = Swift.unsafeBitCast(__p, to: ({fnType}).self)");
        foreach (var line in preamble)
            w.WriteLine(line);
        if (resultDecl != null)
            w.WriteLine(resultDecl);
        if (result is { Kind: ClassOverrideBridge.SlotKind.Class, IsOptional: false } plain)
            w.WriteLine($"if {call} == 0, let __o = __r {{ return Swift.Unmanaged<{plain.BaseSwiftType}>.fromOpaque(__o).takeRetainedValue() }}");
        else if (result != null)
            w.WriteLine($"if {call} == 0 {{ return {resultValue} }}");
        else
            w.WriteLine($"if {call} == 0 {{ return }}");
        w.Indent--;
        w.WriteLine("}");
        var superArgs = Accessor(m) != null ? "p0" : SwiftCallArgs(m);
        w.WriteLine($"{(result != null ? "return " : string.Empty)}{SwiftSuperCall(m, superArgs)}");
    }

    // ==================== C# ====================

    private const string Registry = "global::Swift.Runtime.InteropServices.SwiftOverrideRegistry";
    private const string IntPtrType = "global::System.IntPtr";
    private const string MarshalU1 = "[global::System.Runtime.InteropServices.MarshalAs(global::System.Runtime.InteropServices.UnmanagedType.U1)]";

    // A class argument goes as the object's own handle, as the forward P/Invoke takes it: the
    // marshaller keeps it alive across the call. An optional one goes as the pointer the forward
    // call computed, zero for nil, which the forward method keeps alive itself.
    private static string CsPInvokeParam(ClassOverrideBridge.SlotType shape) =>
        shape.IsBool ? $"{MarshalU1} bool"
        : shape.IsClassRef ? (shape.IsOptional ? IntPtrType : "global::System.Runtime.InteropServices.SafeHandle")
        : shape.CSharpType;

    /// <summary>The type a forward P/Invoke uses: an object pointer for a class reference.</summary>
    private static string CsPInvokeType(ClassOverrideBridge.SlotType shape) =>
        shape.IsClassRef ? IntPtrType : shape.CSharpType;

    /// <summary>
    /// The C# type the bound member declares for a slot value: a property of Swift's <c>Int</c> or
    /// <c>UInt</c> is projected as <c>int</c> or <c>uint</c>, as the property emitter narrows it.
    /// A method keeps the native-width type.
    /// </summary>
    private static string MemberCSharpType(MethodDecl method, ClassOverrideBridge.SlotType shape) =>
        Accessor(method) != null ? NativeIntOverloadEmitter.NarrowNativeIntType(shape.CSharpType) : shape.CSharpType;

    /// <summary>
    /// <see cref="MemberCSharpType"/> as <c>typeof</c> names it: a nullable reference type is the
    /// reference type itself.
    /// </summary>
    private static string MemberTypeOfName(MethodDecl method, ClassOverrideBridge.SlotType shape) =>
        Accessor(method) != null ? NativeIntOverloadEmitter.NarrowNativeIntType(shape.TypeOfName) : shape.TypeOfName;

    /// <summary>
    /// The value a receiver assigns to a property: a native-width value Swift passes narrowed to the
    /// property's projected type with the same checked conversion its getter uses, so a value the
    /// projection cannot hold is reported rather than truncated.
    /// </summary>
    private static string NarrowedSetterValue(Slot slot, ClassOverrideBridge.SlotType shape, string value)
    {
        var narrowed = MemberCSharpType(slot.Method, shape);
        return narrowed == shape.CSharpType
            ? value
            : NativeIntOverloadEmitter.BuildCheckedNarrowingExpression(narrowed, value, CSharpMemberName(slot), nativeMemberName: null)
                ?? throw new InvalidOperationException($"No narrowing conversion to {narrowed}.");
    }

    /// <summary>The C# member name of a slot: the property's name for an accessor.</summary>
    private static string CSharpMemberName(Slot slot) =>
        Accessor(slot.Method) != null ? slot.CSharpName[..^4] : slot.CSharpName;

    /// <summary>
    /// The import of a copy of a forward wrapper: the forward P/Invoke's own signature under the
    /// copy's entry point and name, so the rewritten call passes it the forward call's arguments.
    /// </summary>
    private static void EmitExportImport(CSharpWriter w, string library, ClassOverrideExport export)
    {
        foreach (var line in PInvokeEmitHelper.FormatDeclarationLines(new PInvokeEmissionInfo
        {
            LibraryPath = library,
            EntryPoint = export.EntryPoint,
            MethodName = export.MethodName,
            ReturnType = export.ReturnType,
            ParametersString = export.Parameters,
            IsUnsafe = export.IsUnsafe,
            CallingConvention = PInvokeCallingConvention.Cdecl,
        }))
            w.WriteLine(line);
        w.WriteLine();
    }

    private static void EmitLibraryImport(CSharpWriter w, string library, string entryPoint)
    {
        // SBW_ exports are cdecl, the platform default, so no [UnmanagedCallConv].
        w.WriteLine($"[global::System.Runtime.InteropServices.LibraryImport(\"{library}\", EntryPoint = \"{entryPoint}\")]");
    }

    private static string CSharpTypeName(ClassDecl c, ITypeDatabase typeDatabase) =>
        typeDatabase.GetTypeRecordOrThrow(c.SwiftTypeName).CSharpTypeName.Name;

    private static string QualifiedCSharpTypeName(ClassDecl c, ITypeDatabase typeDatabase) =>
        "global::" + typeDatabase.GetTypeRecordOrThrow(c.SwiftTypeName).CSharpTypeName.FullyQualifiedName;

    /// <summary><c>Module.Class.member(label:…)</c>, for the lifetime-error message.</summary>
    private static string MemberDescription(ClassDecl c, MethodDecl m) =>
        Accessor(m) is { } accessor
            ? $"{c.SwiftTypeName.ModuleQualifiedName}.{accessor.Property.GetSwiftName()}{(accessor.IsSetter ? " (setter)" : string.Empty)}"
            : $"{c.SwiftTypeName.ModuleQualifiedName}.{m.GetSwiftName()}({string.Concat(Params(m).Select(p => ClassOverrideBridge.SwiftLabel(p.Arg) + ":"))})";

    /// <summary>
    /// A dispatched method as SB1004 names it: the C# name and the CLR names of its parameter
    /// types, for example <c>Transform(System.Int32)</c>.
    /// </summary>
    internal static string DispatchedMemberName(string csharpName, IEnumerable<ClassOverrideBridge.SlotType> parameters) =>
        $"{csharpName}({string.Join(",", parameters.Select(p => p.ClrName))})";

    /// <summary>
    /// The members SB1004 should stay quiet about: each dispatched method, and each property whose
    /// accessors are all dispatched (the slot planning keeps a property's accessors together), each
    /// qualified by the CLR name of the class declaring the member the slot calls, since a subclass
    /// can declare a different member <c>new</c> under the same C# name and parameters. Then the
    /// constructors that allocate the bridge, as <c>.ctor(…)</c>: an instance another constructor
    /// builds dispatches nothing. A native-integer convenience constructor chaining to one of them
    /// builds the same instance, so it is listed too.
    /// </summary>
    private static IEnumerable<string> DispatchedMemberNames(
        ClassPlan plan, ITypeDatabase typeDatabase,
        IReadOnlyList<(MethodDecl Constructor, IReadOnlyList<int> Narrowed)> forwarders) =>
        plan.BridgeSlots
            .Where(slot => Accessor(slot.Method) is not { IsSetter: true })
            .Select(slot => ClrTypeName(slot.Declaring, typeDatabase) + "." + (Accessor(slot.Method) != null
                ? CSharpMemberName(slot)
                : DispatchedMemberName(slot.CSharpName, Params(slot.Method).Select(p => p.Shape))))
            .Concat(plan.ConstructorHooks.Select(init => DispatchedMemberName(".ctor", Params(init).Select(p => p.Shape))))
            .Concat(plan.ConstructorHooks.SelectMany(init => forwarders
                .Where(f => ReferenceEquals(f.Constructor, init))
                .Select(f => ForwarderName(init, f.Narrowed))
                .OfType<string>()))
            .Distinct(StringComparer.Ordinal);

    /// <summary>
    /// A native-integer convenience constructor of <paramref name="init"/> as SB1004 names it, or
    /// null when a narrowed parameter is not a native integer this list can spell.
    /// </summary>
    private static string? ForwarderName(MethodDecl init, IReadOnlyList<int> narrowed)
    {
        var names = new List<string>();
        foreach (var p in Params(init))
        {
            var name = !narrowed.Contains(p.Index) ? p.Shape.ClrName : p.Shape.ClrName switch
            {
                "System.IntPtr" => "System.Int32",
                "System.UIntPtr" => "System.UInt32",
                "System.IntPtr?" => "System.Int32?",
                "System.UIntPtr?" => "System.UInt32?",
                _ => null,
            };
            if (name is null)
                return null;
            names.Add(name);
        }
        return $".ctor({string.Join(",", names)})";
    }

    private static string ClrTypeName(ClassDecl c, ITypeDatabase typeDatabase) =>
        typeDatabase.GetTypeRecordOrThrow(c.SwiftTypeName).CSharpTypeName.FullyQualifiedName;

    private static void EmitCSharpPart(
        CSharpWriter w, ClassPlan plan, Dictionary<ClassDecl, ClassPlan> plans,
        ITypeDatabase typeDatabase, string library, string module,
        IReadOnlyList<(MethodDecl Constructor, IReadOnlyList<int> Narrowed)> forwarders)
    {
        var c = plan.Class;
        var self = CSharpTypeName(c, typeDatabase);
        w.WriteLine();
        if (plan.HasBridge)
            w.WriteLine("[global::System.Diagnostics.CodeAnalysis.DynamicallyAccessedMembers(global::System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes.PublicMethods)]");
        // Tells SB1004 which overrides Swift reaches, so it warns only on the rest.
        if (plan.HasBridge)
            w.WriteLine($"[global::Swift.Runtime.SwiftDispatchedOverrides({string.Join(", ", DispatchedMemberNames(plan, typeDatabase, forwarders).Select(name => $"\"{name}\""))})]");
        w.WriteLine($"partial class {self}");
        w.WriteLine("{");
        w.Indent++;

        // Swift's implementation of each hooked slot, for the forward call on a bridge instance.
        foreach (var (m, _) in plan.MethodHooks)
        {
            if (plan.Exports.TryGetValue(m, out var export))
            {
                EmitExportImport(w, library, export);
                continue;
            }
            var parameters = Params(m).Select(p => $"{CsPInvokeParam(p.Shape)} p{p.Index}").Append($"{IntPtrType} self");
            var result = Result(m);
            EmitLibraryImport(w, library, ClassOverrideBridge.SuperEntryPoint(c, m));
            if (result is { IsBool: true })
                w.WriteLine("[return: global::System.Runtime.InteropServices.MarshalAs(global::System.Runtime.InteropServices.UnmanagedType.U1)]");
            w.WriteLine($"private static partial {(result is { } r ? CsPInvokeType(r) : "void")} {ClassOverrideBridge.SuperMethodName(m)}({string.Join(", ", parameters)});");
            w.WriteLine();
        }

        if (plan.ConstructorHooks.Count > 0)
        {
            if (plan.HasBridge)
                EmitDispatch(w, plan, typeDatabase, library, module, self);
            else
                EmitInertDispatch(w, plan, self);
        }

        w.Indent--;
        w.WriteLine("}");
    }

    /// <summary>
    /// The constructor members for a class whose chain has no dispatched slot: nothing is ever
    /// overridden, so every constructor allocates the class itself.
    /// </summary>
    private static void EmitInertDispatch(CSharpWriter w, ClassPlan plan, string self)
    {
        w.WriteLine($"private static ulong __SBOverrideBegin({self} peer) => 0;");
        w.WriteLine();
        foreach (var init in plan.ConstructorHooks)
        {
            // Never called: the mask is always 0. It only has to declare what the constructor calls.
            if (plan.Exports.TryGetValue(init, out var export))
            {
                w.WriteLine($"private static {(export.IsUnsafe ? "unsafe " : string.Empty)}{export.ReturnType} {export.MethodName}({export.Parameters}) => throw new global::System.Diagnostics.UnreachableException();");
                w.WriteLine();
                continue;
            }
            var parameters = Params(init).Select(p => $"{p.Shape.CSharpType} p{p.Index}");
            w.WriteLine($"private static {IntPtrType} {ClassOverrideBridge.InitMethodName(init)}({string.Join(", ", parameters)}) => throw new global::System.Diagnostics.UnreachableException();");
            w.WriteLine();
        }
        w.WriteLine($"private static void __SBOverrideActivate<TRoot>({self} peer, global::Swift.Runtime.SwiftClassHandle<TRoot> handle, ulong mask) where TRoot : global::Swift.Runtime.ISwiftObject {{ }}");
    }

    private static void EmitDispatch(CSharpWriter w, ClassPlan plan, ITypeDatabase typeDatabase, string library, string module, string self)
    {
        var c = plan.Class;
        var slots = plan.BridgeSlots;
        const string DamPublicMethods = "[global::System.Diagnostics.CodeAnalysis.DynamicallyAccessedMembers(global::System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes.PublicMethods)]";

        w.WriteLine("private static readonly global::System.Collections.Concurrent.ConcurrentDictionary<global::System.Type, ulong> __sbOverrideMasks = new();");
        w.WriteLine("private static readonly object __sbOverrideInstallLock = new();");
        w.WriteLine("private static int __sbOverrideInstalled;");
        w.WriteLine();

        // Which slots the object under construction overrides: none for the class itself.
        w.WriteLine($"private static ulong __SBOverrideBegin({self} peer)");
        w.WriteLine("{");
        w.Indent++;
        w.WriteLine("var actual = peer.GetType();");
        w.WriteLine($"if (actual == typeof({self}))");
        w.WriteLine("    return 0;");
        w.WriteLine("if (!__sbOverrideMasks.TryGetValue(actual, out var mask))");
        w.WriteLine("{");
        w.WriteLine("    mask = __SBOverrideComputeMask(actual);");
        w.WriteLine("    __sbOverrideMasks.TryAdd(actual, mask);");
        w.WriteLine("}");
        w.WriteLine("if (mask != 0)");
        w.WriteLine("    __SBOverrideEnsureInstalled();");
        w.WriteLine("return mask;");
        w.Indent--;
        w.WriteLine("}");
        w.WriteLine();

        w.WriteLine($"private static ulong __SBOverrideComputeMask({DamPublicMethods} global::System.Type actual)");
        w.WriteLine("{");
        w.Indent++;
        w.WriteLine("ulong mask = 0;");
        for (var j = 0; j < slots.Count; j++)
        {
            var slot = slots[j];
            var types = string.Join(", ", Params(slot.Method).Select(p => $"typeof({MemberTypeOfName(slot.Method, p.Shape)})"));
            var name = Accessor(slot.Method) is { } accessor
                ? (accessor.IsSetter ? "set_" : "get_") + CSharpMemberName(slot)
                : slot.CSharpName;
            w.WriteLine($"if ({Registry}.IsOverridden(actual, typeof({self}), typeof({QualifiedCSharpTypeName(slot.Declaring, typeDatabase)}), \"{name}\", new global::System.Type[] {{ {types} }}))");
            w.WriteLine($"    mask |= 1UL << {j};");
        }
        w.WriteLine("return mask;");
        w.Indent--;
        w.WriteLine("}");
        w.WriteLine();

        w.WriteLine("private static unsafe void __SBOverrideEnsureInstalled()");
        w.WriteLine("{");
        w.Indent++;
        w.WriteLine("if (global::System.Threading.Volatile.Read(ref __sbOverrideInstalled) != 0)");
        w.WriteLine("    return;");
        w.WriteLine("lock (__sbOverrideInstallLock)");
        w.WriteLine("{");
        w.Indent++;
        w.WriteLine("if (__sbOverrideInstalled != 0)");
        w.WriteLine("    return;");
        w.WriteLine($"var table = stackalloc {IntPtrType}[{slots.Count}];");
        for (var j = 0; j < slots.Count; j++)
            w.WriteLine($"table[{j}] = ({IntPtrType})({ReceiverPointerType(slots[j].Method)})&__SBOverrideReceive_{j};");
        w.WriteLine($"__SBOverrideInstall(table, {slots.Count});");
        w.WriteLine("global::System.Threading.Volatile.Write(ref __sbOverrideInstalled, 1);");
        w.Indent--;
        w.WriteLine("}");
        w.Indent--;
        w.WriteLine("}");
        w.WriteLine();

        w.WriteLine($"private static unsafe void __SBOverrideActivate<TRoot>({self} peer, global::Swift.Runtime.SwiftClassHandle<TRoot> handle, ulong mask) where TRoot : global::Swift.Runtime.ISwiftObject");
        w.WriteLine($"    => {Registry}.Activate(peer, handle, mask, &__SBOverrideActivateNative, &__SBOverrideDeactivateNative);");
        w.WriteLine();

        for (var j = 0; j < slots.Count; j++)
            EmitReceiver(w, slots[j], j, QualifiedCSharpTypeName(slots[j].Declaring, typeDatabase));

        foreach (var init in plan.ConstructorHooks)
        {
            if (plan.Exports.TryGetValue(init, out var export))
            {
                EmitExportImport(w, library, export);
                continue;
            }
            var parameters = Params(init).Select(p => $"{CsPInvokeParam(p.Shape)} p{p.Index}");
            EmitLibraryImport(w, library, ClassOverrideBridge.InitEntryPoint(c, init));
            w.WriteLine($"private static partial {IntPtrType} {ClassOverrideBridge.InitMethodName(init)}({string.Join(", ", parameters)});");
            w.WriteLine();
        }
        EmitLibraryImport(w, library, InstallEntryPoint(c, module));
        w.WriteLine($"private static unsafe partial void __SBOverrideInstall({IntPtrType}* table, nint count);");
        w.WriteLine();
        EmitLibraryImport(w, library, ActivateEntryPoint(module));
        w.WriteLine($"private static partial void __SBOverrideActivateNative({IntPtrType} self, long id, ulong mask);");
        w.WriteLine();
        EmitLibraryImport(w, library, DeactivateEntryPoint(module));
        w.WriteLine($"private static partial void __SBOverrideDeactivateNative({IntPtrType} self);");
        w.WriteLine();
        EmitLibraryImport(w, library, CurrentIdEntryPoint(module));
        w.WriteLine($"private static partial long __SBOverrideCurrentIdNative({IntPtrType} self);");
    }

    /// <summary>The C parameters of a slot's receiver, after the instance and its id, as (type, name) pairs.</summary>
    private static IEnumerable<(string Type, string Name)> ReceiverParams(MethodDecl m)
    {
        foreach (var (_, shape, i) in Params(m))
        {
            switch (shape.Kind)
            {
                case ClassOverrideBridge.SlotKind.String:
                    yield return ("byte*", $"p{i}");
                    yield return ("nint", $"p{i}_n");
                    break;
                case ClassOverrideBridge.SlotKind.Class:
                    yield return (IntPtrType, $"p{i}");
                    break;
                default:
                    yield return (shape.ScalarUcoType, $"p{i}");
                    if (shape.IsOptional)
                        yield return ("byte", $"p{i}_h");
                    break;
            }
        }
        switch (Result(m))
        {
            case { Kind: ClassOverrideBridge.SlotKind.Class }:
                yield return ($"{IntPtrType}*", "result");
                break;
            case { Kind: ClassOverrideBridge.SlotKind.String }:
                yield return ($"{IntPtrType}*", "result");
                yield return ("nint*", "result_n");
                break;
            case { } r:
                yield return ($"{r.ScalarUcoType}*", "result");
                if (r.IsOptional)
                    yield return ("byte*", "result_h");
                break;
        }
    }

    private static string ReceiverPointerType(MethodDecl m)
    {
        var types = new List<string> { IntPtrType, "long" };
        types.AddRange(ReceiverParams(m).Select(p => p.Type));
        types.Add("int");
        return $"delegate* unmanaged[Cdecl]<{string.Join(", ", types)}>";
    }

    /// <summary>A receiver's argument as the override takes it, from the C values Swift passed.</summary>
    private static string ReceiverArgument(ClassOverrideBridge.SlotType shape, int i)
    {
        var p = $"p{i}";
        switch (shape.Kind)
        {
            case ClassOverrideBridge.SlotKind.String:
            {
                // Swift lends the bytes for the call; the string copies them.
                var text = $"({p}_n == 0 ? \"\" : global::System.Text.Encoding.UTF8.GetString({p}, checked((int){p}_n)))";
                return shape.IsOptional ? $"({p}_n < 0 ? null : {text})" : text;
            }
            case ClassOverrideBridge.SlotKind.Class:
            {
                // A class argument arrives borrowed; the C# object adopts a reference of its own.
                var instance = $"global::Swift.Runtime.InteropServices.SwiftMarshal.MarshalFromSwiftObject<{shape.BaseCSharpType}>(global::Swift.Runtime.Arc.Retain({p}))";
                return shape.IsOptional ? $"({p} == {IntPtrType}.Zero ? null : {instance})" : instance;
            }
            default:
            {
                var value = shape.IsBool ? $"{p} != 0" : p;
                return shape.IsOptional ? $"({p}_h != 0 ? ({shape.BaseCSharpType}?)({value}) : null)" : value;
            }
        }
    }

    /// <summary>
    /// The callback a bridge slot calls: resolves the registered C# object and calls its override,
    /// writing the result through the pointer. Returns 1 when the object was disposed, telling the
    /// slot to run Swift's implementation.
    /// </summary>
    /// <remarks>
    /// The call goes through <paramref name="declaring"/>, the class that declares the slot's
    /// member: a class between it and the bridge's class can declare a different member <c>new</c>
    /// under the same C# name, which a call through the bridge's class would reach instead.
    /// </remarks>
    private static void EmitReceiver(CSharpWriter w, Slot slot, int index, string declaring)
    {
        var m = slot.Method;
        var result = Result(m);
        var parameters = new List<string> { $"{IntPtrType} self", "long id" };
        parameters.AddRange(ReceiverParams(m).Select(p => $"{p.Type} {p.Name}"));
        var args = Params(m).Select(p => ReceiverArgument(p.Shape, p.Index)).ToList();
        var target = $"(({declaring})peer).{CSharpMemberName(slot)}";
        var call = Accessor(m) is { } accessor
            ? (accessor.IsSetter ? $"{target} = {NarrowedSetterValue(slot, Params(m).Single().Shape, args[0])}" : target)
            : $"{target}({string.Join(", ", args)})";

        w.WriteLine("[global::System.Runtime.InteropServices.UnmanagedCallersOnly(CallConvs = new[] { typeof(global::System.Runtime.CompilerServices.CallConvCdecl) })]");
        w.WriteLine($"private static unsafe int __SBOverrideReceive_{index}({string.Join(", ", parameters)})");
        w.WriteLine("{");
        w.Indent++;
        UcoGuardEmitter.EmitOpen(w);
        w.WriteLine($"if (!{Registry}.TryAdmit(id, self, &__SBOverrideCurrentIdNative, \"{MemberDescription(slot.Declaring, m)}\", out var peer))");
        w.WriteLine("    return 1;");
        // The admitted call holds the object's handle open until it ends: a Dispose meanwhile
        // leaves the closing to it, so the override can still call the object.
        w.WriteLine("try");
        w.WriteLine("{");
        w.Indent++;
        switch (result)
        {
            case { Kind: ClassOverrideBridge.SlotKind.Class } cr:
                // Swift takes the result +1.
                if (cr.IsOptional)
                {
                    w.WriteLine($"var __o = {call};");
                    w.WriteLine("if (__o is null)");
                    w.WriteLine($"    *result = {IntPtrType}.Zero;");
                    w.WriteLine("else");
                    w.WriteLine("{");
                    w.Indent++;
                }
                else
                {
                    w.WriteLine($"var __o = {call} ?? throw new global::System.InvalidOperationException(\"{CSharpMemberName(slot)} returned null to Swift, which requires an instance.\");");
                }
                // The handle stays open while Swift's reference is taken, even if another thread disposes __o.
                w.WriteLine("var __h = __o.Payload;");
                w.WriteLine("var __added = false;");
                w.WriteLine("try");
                w.WriteLine("{");
                w.WriteLine("    __h.DangerousAddRef(ref __added);");
                w.WriteLine("    *result = global::Swift.Runtime.Arc.Retain(__h.DangerousGetHandle());");
                w.WriteLine("}");
                w.WriteLine("finally");
                w.WriteLine("{");
                w.WriteLine("    if (__added)");
                w.WriteLine("        __h.DangerousRelease();");
                w.WriteLine("}");
                if (cr.IsOptional)
                {
                    w.Indent--;
                    w.WriteLine("}");
                }
                break;
            case { Kind: ClassOverrideBridge.SlotKind.String } sr:
                // Swift takes the UTF-8 over and frees it; an empty string allocates nothing.
                w.WriteLine(sr.IsOptional
                    ? $"var __s = {call};"
                    : $"var __s = {call} ?? throw new global::System.InvalidOperationException(\"{CSharpMemberName(slot)} returned null to Swift, which requires a string.\");");
                if (sr.IsOptional)
                {
                    w.WriteLine("if (__s is null)");
                    w.WriteLine("{");
                    w.WriteLine($"    *result = {IntPtrType}.Zero;");
                    w.WriteLine("    *result_n = -1;");
                    w.WriteLine("}");
                    w.WriteLine("else");
                    w.WriteLine("{");
                    w.Indent++;
                }
                w.WriteLine("var __n = global::System.Text.Encoding.UTF8.GetByteCount(__s);");
                w.WriteLine("var __b = __n == 0 ? null : (byte*)global::System.Runtime.InteropServices.NativeMemory.Alloc((nuint)__n);");
                w.WriteLine("if (__n != 0)");
                w.WriteLine("    global::System.Text.Encoding.UTF8.GetBytes(__s, new global::System.Span<byte>(__b, __n));");
                w.WriteLine($"*result = ({IntPtrType})__b;");
                w.WriteLine("*result_n = __n;");
                if (sr.IsOptional)
                {
                    w.Indent--;
                    w.WriteLine("}");
                }
                break;
            case { IsOptional: true } or:
                w.WriteLine($"var __v = {call};");
                w.WriteLine("*result_h = __v.HasValue ? (byte)1 : (byte)0;");
                w.WriteLine(or.IsBool
                    ? "*result = __v.GetValueOrDefault() ? (byte)1 : (byte)0;"
                    : "*result = __v.GetValueOrDefault();");
                break;
            case { } rr:
                w.WriteLine(rr.IsBool ? $"*result = {call} ? (byte)1 : (byte)0;" : $"*result = {call};");
                break;
            default:
                w.WriteLine($"{call};");
                break;
        }
        w.WriteLine("return 0;");
        w.Indent--;
        w.WriteLine("}");
        w.WriteLine("finally");
        w.WriteLine("{");
        w.WriteLine($"    {Registry}.EndCall(peer);");
        w.WriteLine("}");
        UcoGuardEmitter.EmitClose(w, UcoGuardEmitter.UcoFaultPolicy.FailFast);
        w.Indent--;
        w.WriteLine("}");
        w.WriteLine();
    }
}
