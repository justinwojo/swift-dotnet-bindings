// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

namespace BindingsGeneration;

/// <summary>
/// Emits per-enum-case @_cdecl Swift wrappers for complex enum case constructors
/// (cases with associated values). Routes the P/Invoke through C calling convention
/// to eliminate CallConvSwift ABI mismatches on NativeAOT/ARM64.
///
/// For each complex case, generates a @_cdecl free function that:
/// - Receives C-compatible parameters for each associated value
/// - Constructs the enum case value
/// - Writes the result to a result pointer via initializeMemory(as:)
///
/// Associated value param mapping reuses CdeclParamMapper.Map().
/// State tracked on <see cref="ModuleEmissionContext"/>.
/// </summary>
public static class EnumCaseWrapperEmitter
{
    /// <summary>
    /// Pure query: determines whether an enum case factory should use a @_cdecl wrapper.
    /// </summary>
    public static bool ShouldEmitCaseFactoryWrapper(
        EnumDecl enumDecl,
        EnumCaseDecl caseDecl,
        ITypeDatabase typeDatabase)
    {
        // 1. xcframework mode required (wrapper library must exist)
        if (!WrapperValidation.IsXCFrameworkMode(typeDatabase))
            return false;

        // 2. Skip generic enums AND enums nested in a generic parent — type-metadata
        // routing is not yet supported for enum case factories. The Swift ABI digester
        // stamps the outer generic signature onto a nested decl, so a non-generic-looking
        // enum nested in a generic parent (struct Outer<T> { enum E { case n(Int32) } })
        // normally already reports IsGeneric == true; either way, constructing Outer<T>.E
        // needs T's metadata, which the @_cdecl wrapper does not route. Consulting
        // IsInheritedGenericContext brings this gate in line with the constructor/method/
        // property wrapper emitters (all of which already decline inherited generic context)
        // and fail-closes the edge where the nested enum's own generic signature is absent
        // from the ABI: without it, the wrapper would be emitted with no metadata params
        // while the C# side injects the inherited PInvokeHelperContext's metadata params —
        // a C#/Swift signature mismatch. Correct metadata-aware routing is Session 8.
        if (enumDecl.IsGeneric || WrapperValidation.IsInheritedGenericContext(enumDecl))
            return false;

        // 2b. The enum — or any type enclosing it — is module-internal. The factory wrapper body
        // names the case through its full module-qualified path (Module.Outer.Inner.case), which
        // the separate wrapper-compilation module cannot spell for an internal link, so swiftc
        // rejects it. Consulting the shared predicate keeps this plane deriving from the same
        // fact as the C# planner and the other wrapper emitters, instead of a private predicate
        // that must stay accidentally equal to theirs.
        if (WrapperValidation.IsTypeOrEnclosingModuleInternal(enumDecl))
            return false;

        // 3. Each associated value must be mappable to @_cdecl params
        foreach (var assocValue in caseDecl.AssociatedValues)
        {
            if (!IsSupportedAssociatedValueType(assocValue, typeDatabase))
                return false;
        }

        return true;
    }

    /// <summary>
    /// Returns true if an associated value type can be mapped to @_cdecl params.
    /// Supported: primitives, strings, classes, enums, structs, protocol existentials,
    /// generic containers (Optional, Array, Dictionary, Set), closures (not supported).
    /// </summary>
    private static bool IsSupportedAssociatedValueType(TypeSpec typeSpec, ITypeDatabase typeDatabase)
    {
        // Metatype values (bare or Optional<Metatype>) collapse to AnyType in MetatypeStrategy
        // and have no @_cdecl-compatible representation. Reject before tuple recursion or
        // generic-container allowance, otherwise CdeclParamMapper.Map emits invalid wrappers.
        if (WrapperValidation.IsMetatypeTypeIncludingOptional(typeSpec))
            return false;

        // Closures can't be passed as @_cdecl params easily
        if (typeSpec is ClosureTypeSpec)
            return false;

        // Tuples: each element must be supported AND ABI-compatible for pointer transport.
        // The @_cdecl wrapper receives the tuple as UnsafeRawPointer and does .load(as: SwiftTuple.self),
        // so the C# memory layout must exactly match the Swift tuple layout. Types whose C# P/Invoke
        // representation differs in size from the Swift type (strings, existentials, generic containers,
        // non-frozen structs) would cause a layout mismatch. Those tuples fall back to CallConvSwift.
        if (typeSpec is TupleTypeSpec tuple)
        {
            foreach (var elem in tuple.Elements)
            {
                if (!IsSupportedAssociatedValueType(elem, typeDatabase))
                    return false;
                if (!IsTupleElementAbiCompatible(elem, typeDatabase))
                    return false;
            }
            return true;
        }

        // Generic type parameters (from generic enums) — blocked by IsGeneric check above
        if (typeSpec is NamedTypeSpec named && TypeSpecHelpers.IsGenericTypeParameter(named.Name))
            return false;

        // Everything else: primitives, strings, classes, enums, structs, containers,
        // protocol existentials — all handled by GetCdeclParamMapping
        return true;
    }

    /// <summary>
    /// Returns true if a tuple element type has a C# P/Invoke representation whose memory
    /// layout matches the Swift type, making it safe for pointer-based tuple transport
    /// in @_cdecl wrappers. Types with mismatched sizes (e.g., String is 16 bytes in Swift
    /// but IntPtr/8 bytes in C#) would cause Swift's .load(as:) to read incorrect data.
    /// </summary>
    private static bool IsTupleElementAbiCompatible(TypeSpec element, ITypeDatabase typeDatabase)
    {
        // String: C# P/Invoke uses IntPtr (8 bytes) but Swift String is 16 bytes
        if (element is NamedTypeSpec named && named.Name == "Swift.String")
            return false;

        // Foundation.Data: similar size mismatch
        if (element is NamedTypeSpec dataSpec && dataSpec.Name == "Foundation.Data")
            return false;

        // Protocol existentials: ExistentialContainer layout may not match tuple element layout
        if (element is ProtocolListTypeSpec)
            return false;

        // Generic containers (Optional<T>, Array<T>, etc.): C# uses lowered IntPtr
        if (CdeclParamMapper.IsGenericContainerType(element))
            return false;

        // Nested tuples: would need recursive layout matching
        if (element is TupleTypeSpec)
            return false;

        // Closures: not C-representable
        if (element is ClosureTypeSpec)
            return false;

        // Named types: check against type database
        if (element is NamedTypeSpec namedElement)
        {
            // Primitives (Int, Bool, Float, etc.) are always bit-for-bit ABI-identical
            if (CdeclParamMapper.IsCdeclPrimitive(element))
                return true;

            // Non-primitive named types must be in the database to verify their kind
            if (!typeDatabase.TryGetTypeRecord(namedElement, out var record))
                return false; // Unknown type — can't verify layout safety

            // Classes: C# tuple stores managed object reference, but Swift expects a native
            // object pointer (Unmanaged.fromOpaque). Taking &valueTuple doesn't rewrite
            // managed references into native handles.
            if (record.Kind == TypeRecordKind.Class)
                return false;

            // ObjC-bridged/rooted types: same issue as classes — managed wrapper vs native pointer
            if (MarshallingHelpers.IsObjCBridged(record) || MarshallingHelpers.IsObjCRooted(record))
                return false;

            // Enums: the non-tuple @_cdecl path reconstructs enums via init(rawValue:) or
            // unsafe memory load to handle widened C# representation vs compact Swift storage.
            // Tuple pointer transport skips that per-element reconstruction.
            if (record.Kind == TypeRecordKind.Enum)
                return false;

            // Non-frozen structs: C# uses IntPtr (SafeHandle) but Swift struct has unknown size
            if (record.Kind == TypeRecordKind.Struct && !MarshallingHelpers.IsTypeFrozen(record))
                return false;

            // Frozen structs with memory management (ref-type fields): C# IntPtr vs Swift struct size
            if (record.Kind == TypeRecordKind.Struct && MarshallingHelpers.RequiresMemoryManagement(record))
                return false;

            // Frozen blittable structs: same field layout, same padding — ABI-identical
            return true;
        }

        // Non-named types that weren't caught above: not safe
        return false;
    }

    /// <summary>
    /// The string a case's wrapper symbols hash: its mangled name, which is unique per case except
    /// among cases that share a base name and payload types (<c>circle(radius: Double)</c>,
    /// <c>circle(diameter: Double)</c>), where Swift mangles alike. Those add their full Swift name,
    /// so each case gets its own wrapper; every other case keeps the symbol it always had.
    /// </summary>
    public static string GetCaseSymbolIdentity(EnumDecl enumDecl, EnumCaseDecl caseDecl)
        => enumDecl.Cases.Any(c => !ReferenceEquals(c, caseDecl) && c.MangledName == caseDecl.MangledName)
            ? $"{caseDecl.MangledName}|{caseDecl.FullSwiftName}"
            : caseDecl.MangledName;

    /// <summary>
    /// Gets the @_cdecl symbol name for an enum case factory wrapper.
    /// </summary>
    public static string GetCaseFactorySymbolName(string moduleName, string enumTypeName, string caseName, string mangledName)
    {
        var hash = EmitterUtility.DeterministicHash8(mangledName);
        var safeTypeName = enumTypeName.Replace(".", "_");
        return $"SBW_{moduleName}_{safeTypeName}_{caseName}_{hash}";
    }

    /// <summary>
    /// Emits a @_cdecl Swift wrapper function for an enum case constructor.
    /// The wrapper receives C-compatible associated value parameters,
    /// constructs the enum case, and writes the result to a result pointer.
    /// </summary>
    public static void EmitSwiftCaseFactoryWrapper(
        SwiftWriter swiftWriter,
        EnumDecl enumDecl,
        EnumCaseDecl caseDecl,
        string symbolName,
        MethodEnvironment env,
        ModuleEmissionContext? ctx = null)
    {
        ctx ??= ModuleEmissionContext.CreateImplicitFallback();

        // enum case factories live in the constructor bucket; no
        // method/property/subscript emitter ever registers symbols here. The cdecl symbol
        // is unique per enum case overload by construction, so the per-kind dedup gate
        // is collision-safe without routing through the structural-identity registry.
        if (!ctx.TryAddConstructorWrapperSymbol(symbolName, DeclIdFactory.ForType(enumDecl)))
            return; // Already emitted

        var moduleDecl = enumDecl.ModuleDecl ?? throw new ArgumentNullException(nameof(enumDecl.ModuleDecl));
        var enumModuleQualifiedName = enumDecl.SwiftTypeName?.ModuleQualifiedName;
        if (enumModuleQualifiedName == null) return;

        // Build parameter list
        var swiftParams = new List<string>();
        var reconstructionLines = new List<string>();
        var callArgs = new List<string>();

        // Associated value parameters. Pre-project the synthetic ArgumentDecls so sibling bindings
        // can be collected up front — a reserved-name escape (e.g. `tag`→`__tag`) must also dodge a
        // sibling associated-value binding literally named `__tag` (the user-vs-sibling reserved-name collision class).
        var assocArgs = new List<ArgumentDecl>();
        var assocLabels = new List<string>();
        for (int i = 0; i < caseDecl.AssociatedValues.Count; i++)
        {
            var assocValue = caseDecl.AssociatedValues[i];
            var label = !string.IsNullOrEmpty(assocValue.TypeLabel) ? assocValue.TypeLabel : $"value{i}";
            assocLabels.Add(label);
            // Create a synthetic ArgumentDecl for GetCdeclParamMapping
            assocArgs.Add(new ArgumentDecl
            {
                SwiftTypeSpec = assocValue,
                Name = assocValue.TypeLabel ?? "_",
                PrivateName = label,
                IsInOut = false,
                IsGeneric = false,
                ParentDecl = null,
                ModuleDecl = moduleDecl
            });
        }
        var assocSiblings = CdeclParamMapper.CollectSiblingBindingNames(assocArgs);
        for (int i = 0; i < assocArgs.Count; i++)
        {
            var (cdeclParam, reconstruction, callArg) = CdeclParamMapper.Map(
                assocArgs[i], assocLabels[i], env, omitLabels: false, useUtf8Strings: true,
                reservedSiblings: assocSiblings);

            swiftParams.Add(cdeclParam);
            if (reconstruction != null)
                reconstructionLines.Add(reconstruction);
            callArgs.Add(callArg);
        }

        // Result pointer (last param — receives the constructed enum value)
        swiftParams.Add("_ resultPtr: Swift.UnsafeMutableRawPointer");

        var swiftParamString = string.Join(", ", swiftParams);
        var swiftFuncName = $"_sbw_case_{caseDecl.Name}_{EmitterUtility.DeterministicHash8(symbolName)}";

        // Build the enum case construction expression
        var caseExpr = BuildCaseConstructionExpr(enumModuleQualifiedName, caseDecl, callArgs);

        // Emit the @_cdecl function
        swiftWriter.WriteLine();
        swiftWriter.WriteLines($$"""
            // Enum case factory @_cdecl wrapper for {{enumModuleQualifiedName}}.{{caseDecl.Name}}.
            // Routes through C calling convention to avoid CallConvSwift crash on NativeAOT.
            """);

        bool needsMainActor = WrapperValidation.NeedsMainActorAnnotation(
            enumDecl, memberIsMainActorIsolated: false);
        // Carry both the case's own availability AND the enclosing type's availability —
        // a case can be introduced later than its enum (e.g., StoreKit
        // ExternalPurchase.NoticeResult.continuedWithExternalPurchaseToken is iOS 17.4
        // even though NoticeResult itself is iOS 15.4).
        WrapperEmitterHelpers.EmitCdeclAnnotation(swiftWriter, symbolName, needsMainActor,
            WrapperEmitterHelpers.MergeAvailabilityFromAncestors(caseDecl.AvailabilityAnnotations, enumDecl));
        swiftWriter.WriteLine($"public func {swiftFuncName}({swiftParamString}) {{");
        swiftWriter.Indent++;

        // Emit parameter reconstruction lines
        foreach (var line in reconstructionLines)
            swiftWriter.WriteLine(line);

        // Construct enum case and write to result pointer
        swiftWriter.WriteLine($"let result = {caseExpr}");
        swiftWriter.WriteLine($"resultPtr.initializeMemory(as: {enumModuleQualifiedName}.self, repeating: result, count: 1)");

        swiftWriter.Indent--;
        swiftWriter.WriteLine("}");
    }

    /// <summary>
    /// Whether an enum can carry a payload bridge (<see cref="EmitSwiftCasePayloadBridge"/>):
    /// the wrapper library exists, the enum is not generic and does not inherit a generic
    /// context (the bridge names the concrete enum type), and the wrapper module can spell it.
    /// </summary>
    public static bool CanEmitCasePayloadBridge(EnumDecl enumDecl, ITypeDatabase typeDatabase)
        => WrapperValidation.IsXCFrameworkMode(typeDatabase)
           && typeDatabase.AsyncLibraryName is not null
           && !enumDecl.IsGeneric
           && !WrapperValidation.IsInheritedGenericContext(enumDecl)
           && !WrapperValidation.IsTypeOrEnclosingModuleInternal(enumDecl)
           && enumDecl.SwiftTypeName?.ModuleQualifiedName is not null;

    /// <summary>
    /// Whether another case of <paramref name="enumDecl"/> has <paramref name="caseDecl"/>'s base
    /// name (<c>link(primary:)</c> beside <c>link(secondary:)</c>). Swift builds such a case by its
    /// full name but has no pattern that names it (every <c>case .link…</c> pattern is ambiguous), so
    /// a payload bridge cannot read it.
    /// </summary>
    public static bool SharesSwiftBaseName(EnumDecl enumDecl, EnumCaseDecl caseDecl)
        => enumDecl.Cases.Any(c => !ReferenceEquals(c, caseDecl) && string.Equals(c.Name, caseDecl.Name, StringComparison.Ordinal));

    /// <summary>
    /// Gets the @_cdecl symbol name for an enum case payload bridge. It carries the same
    /// mangled-name hash as the case factory, so the simulator-only guard matches it too.
    /// </summary>
    public static string GetCasePayloadBridgeSymbolName(string moduleName, string enumTypeName, string caseName, string mangledName)
    {
        var hash = EmitterUtility.DeterministicHash8(mangledName);
        var safeTypeName = enumTypeName.Replace(".", "_");
        return $"SBW_{moduleName}_{safeTypeName}_{caseName}_payload_{hash}";
    }

    /// <summary>
    /// Emits a @_cdecl Swift wrapper that reads a single-value case's payload out of a live
    /// enum value and returns it bridged to its Objective-C object at +1, or nil when the
    /// enum is in another case (or, for an optional payload, holds nil).
    /// <para>
    /// An Objective-C-bridgeable Swift value (<c>URL</c>, <c>IndexPath</c>, <c>Decimal</c>, …)
    /// and a collection of them (<c>[URL]</c>, <c>[String: URL]</c>, <c>Set&lt;URL&gt;</c>) sit
    /// in the enum's memory as Swift values, not as the Objective-C objects they bridge to. A
    /// URL's word is its Swift storage object, and an array of URLs is native array storage
    /// whose <c>objectAtIndex:</c> hands back each element's storage word unbridged. Only
    /// Swift's own bridge (<c>as AnyObject</c>) produces the right object, so extraction runs
    /// it here, as the method-return wrappers do. The caller adopts the returned +1.
    /// </para>
    /// </summary>
    public static void EmitSwiftCasePayloadBridge(
        SwiftWriter swiftWriter,
        EnumDecl enumDecl,
        EnumCaseDecl caseDecl,
        string symbolName,
        bool optionalPayload,
        ModuleEmissionContext? ctx = null)
    {
        ctx ??= ModuleEmissionContext.CreateImplicitFallback();
        if (!ctx.TryAddConstructorWrapperSymbol(symbolName, DeclIdFactory.ForType(enumDecl)))
            return; // Already emitted

        var enumModuleQualifiedName = enumDecl.SwiftTypeName?.ModuleQualifiedName
            ?? throw new InvalidOperationException($"Enum '{enumDecl.Name}' has no module-qualified Swift name.");
        var swiftFuncName = $"_sbw_casepayload_{caseDecl.Name}_{EmitterUtility.DeterministicHash8(symbolName)}";
        var binding = optionalPayload ? "value?" : "value";

        swiftWriter.WriteLine();
        swiftWriter.WriteLines($$"""
            // Enum case payload bridge @_cdecl wrapper for {{enumModuleQualifiedName}}.{{caseDecl.Name}}.
            // Returns the payload bridged to its Objective-C object at +1; the caller adopts it.
            """);
        bool needsMainActor = WrapperValidation.NeedsMainActorAnnotation(
            enumDecl, memberIsMainActorIsolated: false);
        WrapperEmitterHelpers.EmitCdeclAnnotation(swiftWriter, symbolName, needsMainActor,
            WrapperEmitterHelpers.MergeAvailabilityFromAncestors(caseDecl.AvailabilityAnnotations, enumDecl));
        swiftWriter.WriteLine($"public func {swiftFuncName}(_ enumPtr: Swift.UnsafeRawPointer) -> Swift.UnsafeMutableRawPointer? {{");
        swiftWriter.Indent++;
        swiftWriter.WriteLine($"guard case let .{NameProvider.ParserNameToSwift(caseDecl)}({binding}) = enumPtr.assumingMemoryBound(to: {enumModuleQualifiedName}.self).pointee else {{ return nil }}");
        swiftWriter.WriteLine("return Swift.Unmanaged.passRetained(value as Swift.AnyObject).toOpaque()");
        swiftWriter.Indent--;
        swiftWriter.WriteLine("}");
    }

    /// <summary>
    /// Builds the Swift expression for constructing an enum case with associated values.
    /// Example: Module.EnumType.caseName(label1: val1, label2: val2)
    /// </summary>
    private static string BuildCaseConstructionExpr(string enumQualifiedName, EnumCaseDecl caseDecl, List<string> callArgs)
    {
        // When a single associated value is a tuple with multiple elements (e.g.,
        // case fixed(width: CGFloat, height: CGFloat) → ABI stores as one tuple),
        // the @_cdecl wrapper loads the entire tuple value from a pointer. The enum
        // case constructor expects individual arguments, so destructure by field access.
        if (caseDecl.AssociatedValues.Count == 1 &&
            caseDecl.AssociatedValues[0] is TupleTypeSpec tuple &&
            tuple.Elements.Count > 1)
        {
            // Extract the value variable name from the callArg (e.g., "width: widthVal" → "widthVal")
            var singleCallArg = callArgs[0];
            var colonIdx = singleCallArg.IndexOf(": ");
            var valName = colonIdx >= 0 ? singleCallArg.Substring(colonIdx + 2) : singleCallArg;

            // Build destructured args: "width: valName.width, height: valName.height"
            var destructuredArgs = new List<string>();
            for (int i = 0; i < tuple.Elements.Count; i++)
            {
                var element = tuple.Elements[i];
                var elemAccessor = !string.IsNullOrEmpty(element.TypeLabel)
                    ? element.TypeLabel
                    : $"{i}";
                var elemLabel = !string.IsNullOrEmpty(element.TypeLabel)
                    ? $"{element.TypeLabel}: "
                    : "";
                destructuredArgs.Add($"{elemLabel}{valName}.{elemAccessor}");
            }
            return $"{enumQualifiedName}.{NameProvider.ParserNameToSwift(caseDecl)}({string.Join(", ", destructuredArgs)})";
        }

        // `case foo((a, b, ...))` — a single UNLABELED tuple-typed associated value — was
        // flattened upstream into N AssociatedValues (a, b, …) but the constructor still
        // expects ONE tuple parameter. Re-wrap the flattened (bare) call args into a tuple:
        // `foo((a, b))`. Without this Swift rejects `foo(a, b)` with "enum case 'foo'
        // expects a single parameter of type '(A, B)'". The labeled counterpart is handled
        // by the OuterTupleLabel branch below.
        if (caseDecl.IsSingleTuplePayload && callArgs.Count > 1)
        {
            return $"{enumQualifiedName}.{NameProvider.ParserNameToSwift(caseDecl)}(({string.Join(", ", callArgs)}))";
        }

        // `case foo(label: (a:, b:, ...))` was flattened upstream into N AssociatedValues
        // (a, b, …) but the constructor still expects a single labeled tuple parameter.
        // Wrap the flattened call args back into `label: (a: …, b: …)`.
        if (!string.IsNullOrEmpty(caseDecl.OuterTupleLabel) && callArgs.Count > 1)
        {
            return $"{enumQualifiedName}.{NameProvider.ParserNameToSwift(caseDecl)}({caseDecl.OuterTupleLabel}: ({string.Join(", ", callArgs)}))";
        }

        // Standard path: callArgs from GetCdeclParamMapping already include labels
        var argsString = string.Join(", ", callArgs);
        return $"{enumQualifiedName}.{NameProvider.ParserNameToSwift(caseDecl)}({argsString})";
    }
}
