// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

namespace BindingsGeneration;

/// <summary>
/// Async members (methods and <c>get async</c> properties, instance or static) of a generic Swift
/// class, and the static ones of a generic Swift struct, bridged through generic static dispatch.
/// </summary>
/// <remarks>
/// <para>
/// Two things kept these members unbound. On the Swift side, a member of <c>Box&lt;Value&gt;</c>
/// takes its receiver's generic metadata in Swift's implicit registers, which no fixed C# import
/// can fill. On the C# side, the completion callback is an <c>[UnmanagedCallersOnly]</c> method,
/// which can be neither generic nor declared in the generic C# class, so it cannot name the
/// result's type.
/// </para>
/// <para>
/// The Swift half is the async analog of the generic static-dispatch property getter
/// (<c>_SBW_GSPG</c>): a private protocol with one static requirement, conformed to by the class,
/// whose implementation runs in the class's own generic context. The <c>@_cdecl</c> entry point
/// takes the class's generic metadata as ordinary arguments, builds the class metadata with its
/// accessor, opens it as the protocol's metatype and calls the requirement, which launches the
/// Swift task and awaits the member. The result goes back as the address of a value Swift still
/// owns (nil for <c>Void</c> and for an <c>Optional</c>'s <c>nil</c>).
/// </para>
/// <para>
/// A static member takes the same generic metadata and has no receiver: its requirement and entry
/// point drop the receiver argument, the requirement reaches the member through <c>Self</c>, and
/// the C# member is static. A static isolated to a global actor reaches here lifted to async like
/// an isolated instance member. A generic struct's static member is bridged the same way: with no
/// receiver, nothing in the bridge depends on the parent being a class. A struct's instance member
/// would need its value receiver passed by address and copied, which this bridge does not do, so
/// it keeps the generic-parent skip.
/// </para>
/// <para>
/// The C# half keys the callbacks by the call, not by the type: they live in the class's
/// non-generic helper and hand the slot to a <see cref="Swift.Runtime.SwiftAsyncSlotCompletion"/>
/// the public member created with the instantiation in scope, which reads the value with
/// <see cref="Swift.Runtime.SwiftAsyncSlotCompletion.ReadResult{TResult}"/> and completes the task.
/// </para>
/// <para>
/// A member returning <c>Optional</c> of the class's own generic parameter also gets the
/// nil-capable <c>Try…Async</c> companion (see <see cref="NilCapableOptionalCompanion"/>).
/// </para>
/// </remarks>
internal static class GenericParentAsyncBridgeEmitter
{
    /// <summary>How the awaited result reaches C#.</summary>
    internal enum ResultKind
    {
        /// <summary>No value: the callback's slot is nil.</summary>
        Void,

        /// <summary>A value at the slot.</summary>
        Value,

        /// <summary>
        /// <c>Optional</c> of the class's own generic parameter: the unwrapped value at the slot, or
        /// a nil slot for <c>nil</c>.
        /// </summary>
        OptionalGenericParameter,
    }

    /// <summary>What the bridge emits for one member.</summary>
    internal sealed record Plan(
        TypeDecl Parent,
        ResultKind Kind,
        string? CSharpResultType,
        IReadOnlyList<ArgumentDecl> Arguments,
        bool IsStatic);

    private const string ParentBridge = "the generic-parent async bridge";
    private const string EnumBridge = "the enum-receiver async bridge";

    /// <summary>The verdict on one member.</summary>
    internal readonly record struct Verdict(bool IsCandidate, Plan? Plan, string? Refusal)
    {
        public static Verdict NotCandidate => new(false, null, null);
        public static Verdict Refuse(string reason) => new(true, null, reason);
        public static Verdict Accept(Plan plan) => new(true, plan, null);
    }

    /// <summary>
    /// Decides whether <paramref name="method"/> is an async member of a generic class this bridge
    /// owns and, if so, whether it binds. A non-candidate keeps whatever the other gates decide; a
    /// refused candidate is skipped with <see cref="Verdict.Refusal"/>, which names the part of the
    /// signature the bridge does not carry.
    /// </summary>
    internal static Verdict Evaluate(MethodDecl method, ITypeDatabase typeDatabase)
    {
        if (!method.IsAsync || method.IsConstructor || method.IsProtocolExtensionMethod)
            return Verdict.NotCandidate;
        if (method.ParentDecl is not TypeDecl { IsGeneric: true } parent)
            return Verdict.NotCandidate;
        if (parent is not ClassDecl && !(parent is StructDecl && method.MethodType == MethodType.Static))
            return Verdict.NotCandidate;
        if (WrapperValidation.HasMethodOwnGenericParameters(method))
            return Verdict.NotCandidate;

        var what = method.AsyncPropertyName != null ? "Async property" : "Async method";
        var subject = parent is ClassDecl ? "on a generic class" : "on a generic struct";
        if (!WrapperValidation.IsXCFrameworkMode(typeDatabase))
            return Verdict.Refuse($"{what} {subject} needs the generated Swift wrapper, which this run does not build.");
        if (parent is ClassDecl { IsObjCRooted: true })
            return Verdict.Refuse($"{what} on a generic class rooted in Objective-C: the generic-parent async bridge carries pure Swift receivers only.");
        if (MetatypeHelperEmitter.GetTotalPwtParameterCount(parent, typeDatabase) != 0
            || parent.GenericParameters.Any(p => p.GenericConformances.Count > 0))
            return Verdict.Refuse($"{what} {subject} with constrained generic parameters: the generic-parent async bridge passes the {(parent is ClassDecl ? "class" : "struct")}'s metadata only, not its witness tables.");

        return PlanShape(method, parent, what, subject, ParentBridge, typeDatabase, method.MethodType == MethodType.Static);
    }

    /// <summary>
    /// Decides whether <paramref name="method"/>, an instance member of <paramref name="enumDecl"/>
    /// (an enum with cases, projected as a C# enum), is an async member the bridge carries on the
    /// enum's extensions class. The receiver crosses as the enum's scalar, the value the C# enum
    /// member holds, which the wrapper turns back into the case before it awaits the member, as the
    /// enum's synchronous extension members do; no generic metadata is involved. A non-candidate is
    /// not async; a refused candidate is reported with <see cref="Verdict.Refusal"/>.
    /// </summary>
    internal static Verdict EvaluateEnumInstanceMember(MethodDecl method, EnumDecl enumDecl, ITypeDatabase typeDatabase)
    {
        if (!method.IsAsync || method.IsConstructor || method.MethodType == MethodType.Static)
            return Verdict.NotCandidate;
        var what = method.AsyncPropertyName != null ? "Async property" : "Async method";
        const string subject = "of an enum projected as a C# enum";
        if (method.IsMutating)
            return Verdict.Refuse($"{what} {subject} is mutating: the receiver crosses as a copy of the C# enum value, so the change it makes could not reach the caller.");
        for (var ancestor = enumDecl.ParentDecl; ancestor is TypeDecl ancestorType; ancestor = ancestorType.ParentDecl)
        {
            if (ancestorType.IsGeneric)
                return Verdict.Refuse($"{what} {subject} nested in a generic type: the member takes the enclosing type's generic metadata, which the extension member has no instantiation to supply.");
        }
        if (!WrapperValidation.IsXCFrameworkMode(typeDatabase))
            return Verdict.Refuse($"{what} {subject} needs the generated Swift wrapper, which this run does not build.");
        if (WrapperValidation.HasMethodOwnGenericParameters(method))
            return Verdict.Refuse($"{what} {subject} has generic parameters of its own, which the async bridge does not carry.");
        return PlanShape(method, enumDecl, what, subject, EnumBridge, typeDatabase, isStatic: false);
    }

    /// <summary>
    /// The plan for a member whose receiver the caller has accepted: its parameters must be Swift
    /// scalars and its result one the slot can be read as.
    /// </summary>
    private static Verdict PlanShape(MethodDecl method, TypeDecl parent, string what, string subject, string bridge, ITypeDatabase typeDatabase, bool isStatic)
    {
        var arguments = new List<ArgumentDecl>();
        foreach (var arg in method.CSSignature.Skip(1))
        {
            if (arg.SwiftTypeSpec.IsEmptyTuple)
                continue;
            if (arg.IsInOut || arg.SwiftTypeSpec is not NamedTypeSpec { GenericParameters.Count: 0 } named
                || !IsScalarPrimitive(named.Name))
                return Verdict.Refuse($"{what} {subject}: parameter '{arg.Name}' ({arg.SwiftTypeSpec}) is not a Swift scalar, the only parameter shape {bridge} carries.");
            arguments.Add(arg);
        }

        var returnSpec = method.CSSignature[0].SwiftTypeSpec;
        if (WrapperValidation.IsNonCopyableType(returnSpec, typeDatabase, method.ModuleDecl))
            return Verdict.Refuse($"{what} {subject} returns the ~Copyable {returnSpec}, which {bridge} hands over by copy.");

        var genericContext = GenericContext.FromType(parent);
        var parentGenerics = new HashSet<string>(parent.GenericParameters.Select(p => p.TypeName), StringComparer.Ordinal);
        if (returnSpec.IsEmptyTuple)
            return Verdict.Accept(new Plan(parent, ResultKind.Void, null, arguments, isStatic));

        if (returnSpec is NamedTypeSpec { Name: "Swift.Optional", GenericParameters.Count: 1 } optional
            && optional.GenericParameters[0] is NamedTypeSpec { GenericParameters.Count: 0, InnerType: null } wrapped
            && parentGenerics.Contains(wrapped.Name)
            && genericContext.TryResolve(wrapped.Name, out var wrappedCs))
            return Verdict.Accept(new Plan(parent, ResultKind.OptionalGenericParameter, wrappedCs, arguments, isStatic));

        var resultType = ResolveValueResultType(returnSpec, parent, parentGenerics, genericContext, method, typeDatabase, out var refusal);
        refusal = refusal.Replace(ParentBridge, bridge, StringComparison.Ordinal);
        if (resultType == null)
            return Verdict.Refuse($"{what} {subject} returns {returnSpec}: {refusal}");
        return Verdict.Accept(new Plan(parent, ResultKind.Value, resultType, arguments, isStatic));
    }

    /// <summary>
    /// The C# type the slot is read as, for a result the bridge carries by value: the class's own
    /// generic parameter, a Swift primitive, <c>String</c>, or a class or struct declared in the
    /// member's own module (bound over the class's generic parameters or not).
    /// </summary>
    private static string? ResolveValueResultType(
        TypeSpec returnSpec, TypeDecl parent, HashSet<string> parentGenerics, GenericContext genericContext,
        MethodDecl method, ITypeDatabase typeDatabase, out string refusal)
    {
        refusal = "";
        if (returnSpec is not NamedTypeSpec named || named.InnerType != null)
        {
            refusal = "only a nominal result is carried by the generic-parent async bridge.";
            return null;
        }

        if (named.GenericParameters.Count == 0 && parentGenerics.Contains(named.Name))
            return genericContext.TryResolve(named.Name, out var cs) ? cs : null;

        if (named.GenericParameters.Count == 0 && IsScalarPrimitive(named.Name))
            return MethodClosureBridge.GetPInvokePrimitiveType(named);

        if (named.GenericParameters.Count == 0 && named.Name == "Swift.String")
            return "string";

        var moduleName = method.ModuleDecl?.Name;
        if (!typeDatabase.TryGetTypeRecord(SwiftTypeName.FromModuleQualifiedName(named.Name), out var record)
            || record.SwiftTypeName.Module != moduleName)
        {
            refusal = "only the class's generic parameters, Swift primitives, String, and classes and structs of the member's own module are carried by the generic-parent async bridge.";
            return null;
        }
        if (record.Kind is not (TypeRecordKind.Class or TypeRecordKind.Struct)
            || (record.Flags & (TypeRecordFlags.ObjCBridged | TypeRecordFlags.ObjCRooted | TypeRecordFlags.ObjCBridgeable
                | TypeRecordFlags.NonCopyable | TypeRecordFlags.Unemittable | TypeRecordFlags.AbsentAppleProjection)) != 0)
        {
            refusal = "only Swift classes and structs projected as Swift objects are carried by the generic-parent async bridge.";
            return null;
        }

        string csType;
        if (named.GenericParameters.Count == 0)
        {
            csType = record.CSharpTypeName.FullyQualifiedName;
        }
        else
        {
            // Every generic argument must itself resolve: the class's parameters through its
            // context, anything else through the type database. A type that does not falls back to
            // the AnyType placeholder, which no C# type argument stands for.
            if (named.GenericParameters.Any(g => !IsCarriedGenericArgument(g, parentGenerics, typeDatabase, moduleName)))
            {
                refusal = "a generic argument of the result is not one the generic-parent async bridge can name.";
                return null;
            }
            csType = new BoundGenericsHandler(typeDatabase, currentModuleName: moduleName)
                .TranslateBoundGenericTypeToCSharp(named, genericContext, method.ModuleDecl);
        }

        if (csType.Contains("AnyType", StringComparison.Ordinal))
        {
            refusal = $"the result projects to {csType}, which no C# type stands for.";
            return null;
        }
        return csType.StartsWith("global::", StringComparison.Ordinal) ? csType : "global::" + csType;
    }

    /// <summary>
    /// <paramref name="spec"/> as Swift source inside an extension of <paramref name="parent"/>:
    /// the bound module's types qualified as in a wrapper signature, and the class's generic
    /// parameters under their declared names, the ones in scope there (the ABI's <c>τ_0_0</c> names
    /// no type).
    /// </summary>
    internal static string SpellResultType(TypeSpec spec, TypeDecl parent, string? moduleName)
    {
        var rendered = ExistentialBypassEmitter.RenderSwiftTypeSpecForWrapperReturnType(spec, moduleName);
        foreach (var (abiName, declaredName) in WrapperValidation.GetAbiToSugaredNameMap(parent))
            rendered = System.Text.RegularExpressions.Regex.Replace(
                rendered, $@"(?<![\w_]){System.Text.RegularExpressions.Regex.Escape(abiName)}(?![\w_])", declaredName);
        return rendered;
    }

    /// <summary>
    /// A standard-library scalar, the primitives
    /// <see cref="MethodClosureBridge.GetPInvokePrimitiveType"/> maps to their own C# type. The
    /// Core Graphics primitives (<c>CGFloat</c> and the geometry structs) are not among them: that
    /// mapping would carry each as one integer word, which is not how Swift passes them.
    /// </summary>
    internal static bool IsScalarPrimitive(string swiftName)
        => MarshallingHelpers.IsSwiftPrimitive(swiftName) && swiftName.StartsWith("Swift.", StringComparison.Ordinal);

    private static bool IsCarriedGenericArgument(TypeSpec arg, HashSet<string> parentGenerics, ITypeDatabase typeDatabase, string? moduleName)
    {
        if (arg is not NamedTypeSpec { InnerType: null } named)
            return false;
        if (named.GenericParameters.Count == 0)
        {
            if (parentGenerics.Contains(named.Name) || MarshallingHelpers.IsSwiftPrimitive(named.Name) || named.Name == "Swift.String")
                return true;
        }
        return typeDatabase.TryGetTypeRecord(SwiftTypeName.FromModuleQualifiedName(named.Name), out var record)
            && record.SwiftTypeName.Module == moduleName
            && record.Kind is TypeRecordKind.Class or TypeRecordKind.Struct
            && named.GenericParameters.All(g => IsCarriedGenericArgument(g, parentGenerics, typeDatabase, moduleName));
    }

    /// <summary>
    /// Emits the member when <see cref="Evaluate"/> accepts it. Returns false for a non-candidate
    /// and for a refused one (the validation gates record that refusal before emission is reached).
    /// </summary>
    internal static bool TryEmit(CSharpWriter csWriter, SwiftWriter swiftWriter, MethodEnvironment env, ModuleEmissionContext ctx)
    {
        var method = env.MethodDecl;
        if (env.PInvokeHelperContext is not { } helper)
            return false;
        if (Evaluate(method, env.TypeDatabase) is not { Plan: { } plan })
            return false;
        var moduleName = method.ModuleDecl?.Name
            ?? throw new InvalidOperationException("An async member of a generic class needs its module.");

        var parent = plan.Parent;
        var hash = EmitterUtility.DeterministicHash8(method.MangledName);
        var symbol = $"SBW_{moduleName}_{parent.Name.Replace(".", "_")}_{method.Name}_{hash}_GPA";
        if (!ctx.TryAddMethodWrapperSymbol(symbol, DeclIdFactory.ForMethod(method)))
            return false;

        method.UsesWrapperLibrary = true;
        env.PromoteSymbol(symbol);

        var wrapperLibrary = env.TypeDatabase.AsyncLibraryName ?? env.TypeDatabase.GetLibraryPath(moduleName);
        bool throws = method.Throws;

        EmitSwift(swiftWriter, env, plan, symbol, hash, moduleName, throws, ctx);
        var names = EmitHelperBlock(helper, env, plan, symbol, hash, moduleName, wrapperLibrary, throws, ctx);
        EmitPublicMembers(csWriter, env, plan, helper, names);
        return true;
    }

    // ─── Swift ─────────────────────────────────────────────────────────────

    private static void EmitSwift(
        SwiftWriter swiftWriter, MethodEnvironment env, Plan plan, string symbol, string hash,
        string moduleName, bool throws, ModuleEmissionContext ctx)
    {
        var method = env.MethodDecl;
        var parent = plan.Parent;
        CancellationTaskEmitter.EmitIfNeeded(swiftWriter, moduleName, ctx);

        var protocolName = $"_SBW_GPA_{hash}";
        var requirementName = $"_sbw_gpa_{hash}";
        const string callbackType = "@convention(c) (Swift.UnsafeMutableRawPointer?, Swift.Int64) -> Swift.Void";
        const string errorCallbackType = "@convention(c) (Swift.UnsafeRawPointer?, Swift.Int, Swift.UnsafePointer<Swift.CChar>?, Swift.Int32, Swift.Int64, Swift.Int32) -> Swift.Void";

        // Requirement parameters: receiver (an instance member's), the member's arguments, then the
        // completion plumbing.
        var requirementParams = new List<string>();
        var forwardArgs = new List<string>();
        if (!plan.IsStatic)
        {
            requirementParams.Add("_ _self: Swift.UnsafeMutableRawPointer");
            forwardArgs.Add("_self");
        }
        var memberCallArgs = new List<(string Label, string Value)>();
        for (int i = 0; i < plan.Arguments.Count; i++)
        {
            var arg = plan.Arguments[i];
            var swiftType = ((NamedTypeSpec)arg.SwiftTypeSpec).Name;
            requirementParams.Add($"_ _a{i}: {swiftType}");
            forwardArgs.Add($"_a{i}");
            memberCallArgs.Add((ClosureEmitter.GetSwiftArgLabelForCdecl(arg), $"_a{i}"));
        }
        requirementParams.Add($"_ callback: {callbackType}");
        forwardArgs.Add("callback");
        if (throws)
        {
            requirementParams.Add($"_ errorCallback: {errorCallbackType}");
            forwardArgs.Add("errorCallback");
        }
        requirementParams.Add("_ _sbwTask: Swift.Int64");
        requirementParams.Add("_ _sbwCancelKey: Swift.Int64");
        forwardArgs.Add("_sbwTask");
        forwardArgs.Add("_sbwCancelKey");

        // The requirement runs in the class's generic context: `Self` is the instantiation the entry
        // point opened, the receiver of a static member.
        var receiver = plan.IsStatic ? "Self" : "__self";
        var memberExpression = method.AsyncPropertyName is { } propertyName
            ? $"{receiver}.{NameProvider.EscapeSwiftKeyword(propertyName)}"
            : SwiftOverloadCallPinning.SpellAwaitedCall(method, $"{receiver}.{NameProvider.ParserNameToSwift(method)}", memberCallArgs);
        var awaited = (throws ? "try await " : "await ") + memberExpression;

        var availability = WrapperEmitterHelpers.MergeAvailability(method.AvailabilityAnnotations, parent);
        var availabilityPrefix = WrapperEmitterHelpers.BuildAvailabilityHeredocPrefix(availability, "");
        var originAnchor = OriginAnchorEmitter.LineForWrapper(method);
        var requirement = $"static func {requirementName}({string.Join(", ", requirementParams)})";
        var moduleQualifiedName = parent.SwiftTypeName.ModuleQualifiedName;
        bool needsMainActor = WrapperValidation.NeedsMainActorAnnotation(parent, method.IsMainActorIsolated, method.IsNonisolated);

        // The result is spelled out so a member overloaded on its return type alone resolves to the
        // one bound here.
        var resultSpelling = SpellResultType(method.CSSignature[0].SwiftTypeSpec, parent, moduleName);

        var body = new List<string>();
        if (!plan.IsStatic)
            body.Add("let __self = Swift.Unmanaged<Self>.fromOpaque(_self).takeUnretainedValue()");
        body.AddRange(BuildTaskLaunch(awaited, plan.Kind, resultSpelling, throws, needsMainActor, moduleName, ctx));

        swiftWriter.WriteLine();
        swiftWriter.WriteLines($$"""
            {{originAnchor}}
            {{availabilityPrefix}}private protocol {{protocolName}} {
                {{requirement}}
            }
            """);
        swiftWriter.WriteLines($$"""
            {{originAnchor}}
            {{availabilityPrefix}}extension {{moduleQualifiedName}}: {{protocolName}} {
                {{requirement}} {
                    {{string.Join("\n        ", body)}}
                }
            }
            """);

        // The class metadata accessor takes the class's generic metadata (no witness tables: the
        // bridge admits unconstrained classes only).
        var metadataHelper = MetatypeHelperEmitter.EmitMetadataAccessorHelperIfNeeded(swiftWriter, parent, ctx, 0);

        var cdeclParams = new List<string> { $"_ callback: {callbackType}" };
        if (throws)
            cdeclParams.Add($"_ errorCallback: {errorCallbackType}");
        cdeclParams.Add("_ _sbwTask: Swift.Int64");
        cdeclParams.Add("_ _sbwCancelKey: Swift.Int64");
        for (int i = 0; i < plan.Arguments.Count; i++)
            cdeclParams.Add($"_ _a{i}: {((NamedTypeSpec)plan.Arguments[i].SwiftTypeSpec).Name}");
        for (int i = 0; i < parent.GenericParameters.Count; i++)
            cdeclParams.Add($"_ _metadata{i}: Swift.UnsafeRawPointer");
        if (!plan.IsStatic)
            cdeclParams.Add("_ _self: Swift.UnsafeMutableRawPointer");
        var metadataArgs = string.Join(", ", Enumerable.Range(0, parent.GenericParameters.Count).Select(i => $"_metadata{i}"));

        swiftWriter.WriteLine();
        swiftWriter.WriteLine($"// Async member @_cdecl wrapper for {moduleQualifiedName}.{method.AsyncPropertyName ?? method.Name} (generic static dispatch).");
        WrapperEmitterHelpers.EmitSwiftAvailability(swiftWriter, availability);
        swiftWriter.WriteLine($"@_cdecl(\"{symbol}\")");
        swiftWriter.WriteLines($$"""
            public func {{symbol}}({{string.Join(", ", cdeclParams)}}) {
                let parentMeta = {{metadataHelper}}({{metadataArgs}})
                let metatype = Swift.unsafeBitCast(parentMeta, to: Any.Type.self) as! any {{protocolName}}.Type
                metatype.{{requirementName}}({{string.Join(", ", forwardArgs)}})
            }
            """);
    }

    /// <summary>
    /// The Swift that launches the task awaiting <paramref name="awaited"/> and hands its result to
    /// the completion callback: the slot is the address of a value Swift still owns for the length of
    /// the callback (nil for <c>Void</c> and for an <c>Optional</c>'s <c>nil</c>), and a thrown error
    /// goes to the error callback. The cancel key registers the task so C# can cancel it.
    /// </summary>
    internal static List<string> BuildTaskLaunch(
        string awaited, ResultKind kind, string resultSpelling, bool throws, bool needsMainActor,
        string moduleName, ModuleEmissionContext ctx)
    {
        var taskOpen = needsMainActor ? $"{SwiftConcurrencyNames.Task} {{ @MainActor in" : $"{SwiftConcurrencyNames.Task} {{";
        var deliver = kind switch
        {
            ResultKind.Void => new[]
            {
                $"let _: Swift.Void = {awaited}",
                "callback(nil, _sbwTask)",
            },
            ResultKind.OptionalGenericParameter => new[]
            {
                $"if let _value = {awaited} as {resultSpelling} {{",
                "    Swift.withUnsafePointer(to: _value) { callback(Swift.UnsafeMutableRawPointer(mutating: $0), _sbwTask) }",
                "} else {",
                "    callback(nil, _sbwTask)",
                "}",
            },
            _ => new[]
            {
                $"let _value: {resultSpelling} = {awaited}",
                // The slot is borrowed: C# copies the value out before the closure returns.
                "Swift.withUnsafePointer(to: _value) { callback(Swift.UnsafeMutableRawPointer(mutating: $0), _sbwTask) }",
            },
        };

        var body = new List<string>
        {
            "let _entry = _SBWTaskEntry()",
            "_sbwRegisterTask(_sbwCancelKey, _entry)",
            $"let _sbwLaunchedTask = {taskOpen}",
            "    defer { _sbwUnregisterTask(_sbwCancelKey) }",
        };
        if (throws)
        {
            body.Add("    do {");
            body.AddRange(deliver.Select(l => "        " + l));
            body.Add("    } catch {");
            body.AddRange(CatchBody(moduleName, ctx).Select(l => "        " + l));
            body.Add("    }");
        }
        else
        {
            body.AddRange(deliver.Select(l => "    " + l));
        }
        body.Add("}");
        body.Add("if _sbwAssignTask(_entry, _sbwLaunchedTask) { _sbwLaunchedTask.cancel() }");
        return body;
    }

    private static IEnumerable<string> CatchBody(string moduleName, ModuleEmissionContext ctx)
    {
        if (ctx.ErrorTypeOrder.Count > 0)
        {
            yield return $"{ErrorRegistryHelperEmitter.GetSwiftDispatchSymbolName(moduleName)}(error, _sbwTask, errorCallback)";
            yield break;
        }
        yield return "let _isCancelled: Swift.Int32 = (error is _Concurrency.CancellationError) ? 1 : 0";
        yield return "Swift.String(describing: error).withCString { _msgPtr in";
        yield return "    errorCallback(nil, 0, _msgPtr, _isCancelled, _sbwTask, 0)";
        yield return "}";
    }

    // ─── C# helper class ───────────────────────────────────────────────────

    internal sealed record HelperNames(string CompleteField, string? ErrorField, string PInvoke);

    private static HelperNames EmitHelperBlock(
        PInvokeHelperContext helper, MethodEnvironment env, Plan plan, string symbol, string hash,
        string moduleName, string wrapperLibrary, bool throws, ModuleEmissionContext ctx)
    {
        var text = new System.IO.StringWriter();
        var w = new CSharpWriter(text) { Indent = 0 };

        var trailing = new List<string>();
        for (int i = 0; i < plan.Parent.GenericParameters.Count; i++)
            trailing.Add($"global::System.IntPtr metadata{i}");
        if (!plan.IsStatic)
            trailing.Add("global::System.IntPtr self_");

        // The helper is shared by every member of the class; its cancellation imports are written once.
        var names = WriteBridgeImports(w, $"{plan.Parent.SwiftTypeName.ModuleQualifiedName}#{helper.HelperClassName}", "internal",
            wrapperLibrary, moduleName, hash, symbol, $"PInvoke_{env.MethodDecl.Name}_{hash}_GPA", plan.Arguments, trailing, throws, ctx);
        w.Flush();
        helper.RawCodeBlocks.Add(text.ToString());
        return names;
    }

    /// <summary>
    /// Writes the C# half's imports and callbacks into the class that will hold them: the module's
    /// cancellation imports (once per <paramref name="cancelKey"/>), the completion callback (and the
    /// error callback for a throwing member), and the import of the <c>@_cdecl</c> entry point,
    /// which takes the callbacks, the task and cancel keys, the member's scalar arguments, then
    /// <paramref name="trailingParameters"/>.
    /// </summary>
    internal static HelperNames WriteBridgeImports(
        CSharpWriter w, string cancelKey, string cancelVisibility, string wrapperLibrary, string moduleName, string hash,
        string symbol, string pinvokeName, IReadOnlyList<ArgumentDecl> arguments, IEnumerable<string> trailingParameters,
        bool throws, ModuleEmissionContext ctx)
    {
        if (!CancellationTaskEmitter.HasCancelPInvokeForType(cancelKey, ctx))
        {
            CancellationTaskEmitter.MarkCancelPInvokeEmittedForType(cancelKey, ctx);
            w.WriteLines($"""
                [global::System.Runtime.InteropServices.LibraryImport("{wrapperLibrary}", EntryPoint = "{CancellationTaskEmitter.GetCancelSymbolName(moduleName)}")]
                {cancelVisibility} static partial void SBW_CancelTask(long taskId);
                [global::System.Runtime.InteropServices.LibraryImport("{wrapperLibrary}", EntryPoint = "{CancellationTaskEmitter.GetUnregisterSymbolName(moduleName)}")]
                {cancelVisibility} static partial void SBW_UnregisterTask(long taskId);

                """);
        }

        var completeField = $"s_gpaComplete_{hash}";
        var completeMethod = $"GpaComplete_{hash}";
        w.WriteLines($$"""
            internal static unsafe delegate* unmanaged[Cdecl]<global::System.IntPtr, long, void> {{completeField}} = &{{completeMethod}};
            [global::System.Runtime.InteropServices.UnmanagedCallersOnly(CallConvs = new[] { typeof(global::System.Runtime.CompilerServices.CallConvCdecl) })]
            private static void {{completeMethod}}(global::System.IntPtr slot, long task)
            {
            """);
        // CompleteFromNative routes a reader failure into the task; what is left to escape (a context
        // that is not a live call) must not unwind into Swift, so the shared envelope fails fast.
        w.Indent++;
        UcoGuardEmitter.EmitOpen(w);
        w.WriteLine("global::Swift.Runtime.SwiftAsyncSlotCompletion.CompleteFromNative(task, slot);");
        UcoGuardEmitter.EmitClose(w, UcoGuardEmitter.UcoFaultPolicy.FailFast);
        w.Indent--;
        w.WriteLine("}");
        w.WriteLine();

        string? errorField = null;
        if (throws)
        {
            errorField = $"s_gpaError_{hash}";
            var errorMethod = $"GpaError_{hash}";
            var create = ctx.ErrorTypeOrder.Count > 0
                ? $"{ErrorRegistryHelperEmitter.GetFullyQualifiedHelperReference(moduleName, ctx.ResolvedNamespace)}.CreateException(errorTypeId, errorPtr, errorSize, _message)"
                : "new global::Swift.Runtime.SwiftException(_message)";
            w.WriteLines($$"""
                internal static unsafe delegate* unmanaged[Cdecl]<global::System.IntPtr, nint, global::System.IntPtr, int, long, int, void> {{errorField}} = &{{errorMethod}};
                [global::System.Runtime.InteropServices.UnmanagedCallersOnly(CallConvs = new[] { typeof(global::System.Runtime.CompilerServices.CallConvCdecl) })]
                private static void {{errorMethod}}(global::System.IntPtr errorPtr, nint errorSize, global::System.IntPtr errorMessagePtr, int isCancellation, long task, int errorTypeId)
                {
                """);
            w.Indent++;
            UcoGuardEmitter.EmitOpen(w);
            w.WriteLines($$"""
                // A null exception reports cancellation. Building the exception can itself fail;
                // the failure then faults the task, since nothing may unwind into Swift.
                global::System.Exception? _exception = null;
                if (isCancellation == 0)
                {
                    try
                    {
                        var _message = global::System.Runtime.InteropServices.Marshal.PtrToStringUTF8(errorMessagePtr) ?? "Unknown Swift error";
                        _exception = {{create}};
                    }
                    catch (global::System.Exception _marshalFailure)
                    {
                        _exception = _marshalFailure;
                    }
                }
                global::Swift.Runtime.SwiftAsyncSlotCompletion.FailFromNative(task, _exception);
                """);
            UcoGuardEmitter.EmitClose(w, UcoGuardEmitter.UcoFaultPolicy.FailFast);
            w.Indent--;
            w.WriteLine("}");
            w.WriteLine();
        }

        var pinvokeParams = new List<string> { "void* callback" };
        if (throws)
            pinvokeParams.Add("void* errorCallback");
        pinvokeParams.Add("long taskId");
        pinvokeParams.Add("long cancelKey");
        for (int i = 0; i < arguments.Count; i++)
        {
            var arg = arguments[i];
            pinvokeParams.Add(MarshallingHelpers.IsBoolType(arg.SwiftTypeSpec)
                ? $"{MarshallingHelpers.BoolPInvokeParamAttribute} bool a{i}"
                : $"{MethodClosureBridge.GetPInvokePrimitiveType(arg.SwiftTypeSpec)} a{i}");
        }
        pinvokeParams.AddRange(trailingParameters);

        PInvokeEmitHelper.EmitDeclaration(w, new PInvokeEmissionInfo
        {
            LibraryPath = wrapperLibrary,
            EntryPoint = symbol,
            MethodName = pinvokeName,
            ReturnType = "void",
            ParametersString = string.Join(", ", pinvokeParams),
            CallingConvention = PInvokeCallingConvention.Cdecl,
            Visibility = PInvokeVisibility.Internal,
            IsUnsafe = true,
            EmissionContext = ctx,
            EnforceWrapperContract = true,
        });
        return new HelperNames(completeField, errorField, pinvokeName);
    }

    // ─── C# public members ─────────────────────────────────────────────────

    private static void EmitPublicMembers(CSharpWriter csWriter, MethodEnvironment env, Plan plan, PInvokeHelperContext helper, HelperNames names)
    {
        var method = env.MethodDecl;
        var name = env.CSharpMethodName;
        var parameterNames = plan.Arguments.Select(NameProvider.GetCSharpParameterName).ToList();
        var scope = new SyntheticNameScope(parameterNames);
        var ctName = scope.Reserve("cancellationToken");
        var publicParams = plan.Arguments
            .Select((a, i) => $"{MethodClosureBridge.GetPInvokePrimitiveType(a.SwiftTypeSpec)} {parameterNames[i]}")
            .Append($"global::System.Threading.CancellationToken {ctName} = default")
            .ToList();
        var locals = new Locals(scope);

        const string read = "global::Swift.Runtime.SwiftAsyncSlotCompletion.ReadResult";
        var slot = locals.Slot;
        var (resultType, reader) = plan.Kind switch
        {
            ResultKind.Void => ("bool", $"static {slot} => true"),
            ResultKind.OptionalGenericParameter => ($"{plan.CSharpResultType}?", $"static {slot} => {slot} == global::System.IntPtr.Zero ? default : {read}<{plan.CSharpResultType}>({slot})"),
            _ => (plan.CSharpResultType!, $"static {slot} => {read}<{plan.CSharpResultType}>({slot})"),
        };
        var taskType = plan.Kind == ResultKind.Void
            ? "global::System.Threading.Tasks.Task"
            : $"global::System.Threading.Tasks.Task<{resultType}>";

        XmlDocCommentEmitter.EmitMethodDocComment(csWriter, method, parameterNames, cancellationTokenName: ctName);
        AvailabilityAttributeEmitter.EmitBridgedMemberAttributes(csWriter, env);
        WriteMember(csWriter, env, plan, helper, names, name, taskType, resultType, reader, publicParams, parameterNames, ctName, locals);
        // The surface a caller spells: the member's primitive parameters and the trailing token.
        env.EmissionContext?.RecordEmittedApiShape(method, csharpName: name,
            parameterPortion: ModuleEmissionContext.FormatParameterPortion(publicParams.Select(ConcreteProtocolSpecializationEmitter.DeclaredParameterType)));

        if (plan.Kind != ResultKind.OptionalGenericParameter)
            return;

        // The nil-capable companion: Swift's nil is HasValue == false, whatever T is.
        var baseName = name.EndsWith("Async", StringComparison.Ordinal) ? name[..^"Async".Length] : name;
        var companion = NilCapableOptionalCompanion.CompanionName(baseName) + "Async";
        if (NilCapableOptionalCompanion.IsMethodCompanionNameTaken(plan.Parent, companion))
            return;
        var tupleType = $"(bool HasValue, {plan.CSharpResultType} Value)";
        csWriter.WriteLine();
        csWriter.WriteLines($$"""
            /// <summary>
            /// Nil-capable form of <c>{{name}}</c>: the task's <c>HasValue</c> is <see langword="false"/>
            /// when Swift returns <c>nil</c>.
            /// </summary>
            /// <remarks>
            /// <c>{{name}}</c> completes with <c>{{plan.CSharpResultType}}?</c>, which for a value-type
            /// <c>{{plan.CSharpResultType}}</c> is <c>{{plan.CSharpResultType}}</c> itself: Swift's <c>nil</c>
            /// reads back as <c>default</c>. This member tells the two apart.
            /// </remarks>
            """);
        AvailabilityAttributeEmitter.EmitBridgedMemberAttributes(csWriter, env);
        WriteMember(csWriter, env, plan, helper, names, companion, $"global::System.Threading.Tasks.Task<{tupleType}>", tupleType,
            $"static {slot} => {slot} == global::System.IntPtr.Zero ? (false, default!) : (true, {read}<{plan.CSharpResultType}>({slot}))",
            publicParams, parameterNames, ctName, locals);
        if (env.EmissionContext is { } shapes && method.ParentDecl is { } parentDecl)
        {
            shapes.RecordSwiftDeclaration(
                ModuleEmissionContext.BuildApiManifestKey(parentDecl, companion, $"{companion}()", env.TypeDatabase,
                    new ModuleEmissionContext.EmittedApiShape(null,
                        ModuleEmissionContext.FormatParameterPortion(publicParams.Select(ConcreteProtocolSpecializationEmitter.DeclaredParameterType)))),
                method, env.TypeDatabase);
        }
    }

    internal sealed class Locals(SyntheticNameScope scope)
    {
        public string Completion { get; } = scope.Reserve("_completion");
        public string SelfPtr { get; } = scope.Reserve("_selfPtr");
        public string SelfAdded { get; } = scope.Reserve("_selfAdded");
        public string Holder { get; } = scope.Reserve("_holder");
        public string Handle { get; } = scope.Reserve("_gcHandle");
        public string CancelKey { get; } = scope.Reserve("_cancelKey");
        public string Registration { get; } = scope.Reserve("_registration");

        // The lambdas' own parameters and locals: a lambda may not reuse an enclosing name.
        public string Slot { get; } = scope.Reserve("_slot");
        public string State { get; } = scope.Reserve("_state");
        public string StateCompletion { get; } = scope.Reserve("_stateCompletion");
        public string StateToken { get; } = scope.Reserve("_stateToken");
        public string StateId { get; } = scope.Reserve("_stateId");
    }

    private static void WriteMember(
        CSharpWriter csWriter, MethodEnvironment env, Plan plan, PInvokeHelperContext helper, HelperNames names,
        string memberName, string taskType, string resultType, string reader, IReadOnlyList<string> publicParams,
        IReadOnlyList<string> parameterNames, string ctName, Locals l)
    {
        var h = helper.HelperClassName;
        var trailing = helper.GenericTypeParameters
            .Select(t => $"global::Swift.Runtime.TypeMetadata.GetTypeMetadataOrThrow<{t}>().Handle")
            .ToList();
        if (!plan.IsStatic)
            trailing.Add(l.SelfPtr);
        WriteTaskMember(csWriter,
            $"public {(plan.IsStatic ? "static " : "")}{taskType} {memberName}({string.Join(", ", publicParams)})",
            w => AvailabilityAttributeEmitter.EmitBridgedMemberGuard(w, env),
            $"{h}.", retainsSwiftObjectReceiver: !plan.IsStatic, trailing, names,
            plan.Kind == ResultKind.Void, resultType, reader, parameterNames, ctName, l);
    }

    /// <summary>
    /// Writes a Task-returning member that starts the Swift call through
    /// <see cref="HelperNames.PInvoke"/> (reached through <paramref name="helperPrefix"/>) and
    /// completes from its callbacks. <paramref name="retainsSwiftObjectReceiver"/> retains the
    /// instance's Swift object for the length of the call (a value receiver, or none, needs no
    /// retain); <paramref name="trailingCallArguments"/> follow the member's own arguments.
    /// </summary>
    internal static void WriteTaskMember(
        CSharpWriter csWriter, string declaration, Action<CSharpWriter>? writeGuard, string helperPrefix,
        bool retainsSwiftObjectReceiver, IEnumerable<string> trailingCallArguments, HelperNames names,
        bool isVoid, string resultType, string reader, IReadOnlyList<string> parameterNames, string ctName, Locals l)
    {
        var h = helperPrefix;
        var callArgs = new List<string> { $"{h}{names.CompleteField}" };
        if (names.ErrorField != null)
            callArgs.Add($"{h}{names.ErrorField}");
        callArgs.Add($"(long)global::System.Runtime.InteropServices.GCHandle.ToIntPtr({l.Handle})");
        callArgs.Add(l.CancelKey);
        callArgs.AddRange(parameterNames);
        callArgs.AddRange(trailingCallArguments);
        var canceled = isVoid
            ? $"global::System.Threading.Tasks.Task.FromCanceled({ctName})"
            : $"global::System.Threading.Tasks.Task.FromCanceled<{resultType}>({ctName})";

        csWriter.WriteLines($$"""
            {{declaration}}
            {
            """);
        csWriter.Indent++;
        writeGuard?.Invoke(csWriter);
        csWriter.WriteLines($$"""
            unsafe
            {
                var {{l.Completion}} = new global::Swift.Runtime.SwiftAsyncSlotCompletion<{{resultType}}>({{reader}});
            """);
        csWriter.Indent++;
        if (!retainsSwiftObjectReceiver)
        {
            // A static member, or a receiver passed by value, has nothing to retain.
            csWriter.WriteLine($"var {l.Holder} = new global::Swift.Runtime.SwiftAsyncCallHolder {{ Tcs = {l.Completion} }};");
        }
        else
        {
            csWriter.WriteLines($$"""
                // The receiver is retained for the whole call; the holder releases it on completion.
                bool {{l.SelfAdded}} = false;
                _handle.DangerousAddRef(ref {{l.SelfAdded}});
                global::System.IntPtr {{l.SelfPtr}} = _handle.DangerousGetHandle();
                global::Swift.Runtime.Arc.UnknownObjectRetain({{l.SelfPtr}});
                _handle.DangerousRelease();
                var {{l.Holder}} = new global::Swift.Runtime.SwiftAsyncCallHolder { Tcs = {{l.Completion}}, SelfRetain = new global::Swift.Runtime.RetainedSelfPtr({{l.SelfPtr}}), KeepAlives = { (object)this } };
                """);
        }
        csWriter.Indent--;
        csWriter.WriteLines($$"""
                var {{l.Handle}} = global::System.Runtime.InteropServices.GCHandle.Alloc({{l.Holder}}, global::System.Runtime.InteropServices.GCHandleType.Normal);
                if ({{ctName}}.IsCancellationRequested)
                {
                    {{l.Holder}}.Cleanup();
                    {{l.Handle}}.Free();
                    return {{canceled}};
                }
                long {{l.CancelKey}} = global::Swift.Runtime.SwiftAsyncCancellation.NextCancelKey();
                if ({{ctName}}.CanBeCanceled)
                {
                    var {{l.Registration}} = {{ctName}}.Register(
                        static {{l.State}} =>
                        {
                            var ({{l.StateCompletion}}, {{l.StateToken}}, {{l.StateId}}) = ((global::Swift.Runtime.SwiftAsyncSlotCompletion, global::System.Threading.CancellationToken, long)){{l.State}}!;
                            {{h}}SBW_CancelTask({{l.StateId}});
                            {{l.StateCompletion}}.TrySetCanceled({{l.StateToken}});
                        },
                        ((global::Swift.Runtime.SwiftAsyncSlotCompletion){{l.Completion}}, {{ctName}}, {{l.CancelKey}}));
                    {{l.Holder}}.CancellationRegistration = new global::Swift.Runtime.CancellationRegistrationHolder({{l.Registration}}, {{ctName}});
                }
                try
                {
                    {{h}}{{names.PInvoke}}({{string.Join(", ", callArgs)}});
                }
                catch
                {
                    {{l.Holder}}.Cleanup();
                    {{l.Handle}}.Free();
                    {{h}}SBW_UnregisterTask({{l.CancelKey}});
                    throw;
                }
                return {{l.Completion}}.Task;
            }
            """);
        csWriter.Indent--;
        csWriter.WriteLine("}");
    }
}

/// <summary>
/// Bridge adapter for <see cref="GenericParentAsyncBridgeEmitter"/>: async members of a generic
/// class, which no other bridge owns.
/// </summary>
internal sealed class GenericParentAsyncBridgeAdapter : IMethodBridgeEmitter
{
    public BridgeEmitResult? TryEmit(BridgeEmitterContext context)
    {
        if (context.EmissionContext is not { } ctx)
            return null;
        return GenericParentAsyncBridgeEmitter.TryEmit(context.CsWriter, context.SwiftWriter, context.MethodEnv, ctx)
            ? new BridgeEmitResult("GenericParentAsyncBridge",
                "Async member of a generic class bridged through generic static dispatch.")
            : null;
    }
}
