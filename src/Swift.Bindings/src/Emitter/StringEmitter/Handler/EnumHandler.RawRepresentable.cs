// Copyright (c) Microsoft Corporation.
// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using Microsoft.Extensions.Logging;

namespace BindingsGeneration
{
    public partial class EnumHandler
    {
        // Wrapper symbol dedup state stored on ModuleEmissionContext (per-module instance).

        /// <summary>
        /// Records the RawRepresentable surface of a module-internal enum (or one nested in an
        /// internal type) as skipped, and leaves a greppable <c>// Unsupported:</c> tombstone for
        /// each dropped member, instead of emitting <c>FromRawValue</c> plus one case accessor per
        /// case against wrapper symbols the discarded Swift plane never defines.
        /// </summary>
        private const string TombstonedRawValueSurfaceDetails =
            "module-internal raw-representable enum: the wrapper module cannot name its qualified "
            + "path, so the init(rawValue:) and case-by-index @_cdecl wrappers this surface calls "
            + "are never emitted, and the ABI JSON carries no real raw values to construct the "
            + "cases from instead.";

        private void TombstoneRawRepresentableSurface(
            CSharpWriter csWriter,
            EnumDecl enumDecl,
            List<EnumCaseDecl> simpleCases,
            Dictionary<string, string>? propertyRenames,
            EnumCaseNameMap? caseNameMap)
        {
            const string details = TombstonedRawValueSurfaceDetails;

            _logger.LogInformation(
                "Skipping the RawRepresentable surface of enum '{Enum}' — the enum (or a type enclosing it) is module-internal, so its Swift wrapper plane is discarded and every FromRawValue / case accessor would reference an undefined wrapper symbol.",
                enumDecl.Name);

            ReportCollector.RecordMemberSkipped(
                BindingItemKind.Method, "FromRawValue", enumDecl, SkipReason.ModuleInternal, details);
            UnsupportedCommentEmitter.EmitMemberSkipped(
                csWriter, "FromRawValue", BindingItemKind.Method, SkipReason.ModuleInternal,
                details, containingDecl: enumDecl);

            foreach (var caseDecl in simpleCases)
            {
                var caseName = NameProvider.GetFinalMemberName(
                    NameProvider.GetCaseName(caseDecl, caseNameMap), propertyRenames);
                ReportCollector.RecordMemberSkipped(
                    BindingItemKind.Property, caseName, enumDecl, SkipReason.ModuleInternal, details);
                UnsupportedCommentEmitter.EmitMemberSkipped(
                    csWriter, caseName, BindingItemKind.Property, SkipReason.ModuleInternal,
                    details, containingDecl: enumDecl);
            }
        }

        /// <summary>
        /// The enum's RawRepresentable witness <c>init(rawValue:)</c>, the initializer FromRawValue binds
        /// (and a simple enum's C# conversions stand in for), or null when the enum declares none the
        /// binding can name as the witness.
        /// <para>The one labeled rawValue: and taking the raw type by value, which the wrappers call and
        /// whose symbol and floor FromRawValue binds, ahead of another overload the enum declares
        /// (init(rawValue:) on another type or inout, or an unlabeled init(_ rawValue:)). Only a
        /// synchronous, non-throwing initializer with no generic parameters of its own has the
        /// convention the raw-value P/Invokes declare (no async context, error register or extra
        /// metadata arguments), so an async, throwing or generic overload never takes its place.
        /// Generics the initializer inherits from an enclosing generic type are the enum's own context,
        /// which the metadata wrapper supplies. An initializer async only by isolation has a
        /// synchronous symbol and stays.</para>
        /// <para>A labeled by-value initializer whose type is not a spelling of the raw type (a typealias
        /// NamesRawType does not know) is the witness only when it is the only one: with two, nothing
        /// says which the RawRepresentable witness is. An unlabeled or inout initializer is never the
        /// witness.</para>
        /// </summary>
        internal static MethodDecl? FindRawValueInitializer(EnumDecl enumDecl)
        {
            if (!enumDecl.IsRawRepresentable || enumDecl.RawValueTypeName is not { } rawTypeName)
                return null;
            var rawValueInitializers = enumDecl.Methods.Where(m =>
                m.IsConstructor &&
                m.Name == "init" &&
                m.CSSignature.Count == 2 && // Return type + rawValue parameter
                m.CSSignature.Any(a => a.Name == "rawValue" || a.PrivateName == "rawValue") &&
                (!m.IsAsync || m.IsAsyncByIsolation) &&
                !m.Throws &&
                !WrapperValidation.HasMethodOwnGenericParameters(m)).ToList();
            var labeledByValue = rawValueInitializers.Where(m => IsLabeledByValue(m.CSSignature[1])).ToList();
            return labeledByValue.FirstOrDefault(m => NamesRawType(m.CSSignature[1].SwiftTypeSpec, rawTypeName))
                ?? (labeledByValue.Count == 1 ? labeledByValue[0] : null);
        }

        /// <summary>
        /// Emits RawRepresentable support for enums with simple cases.
        /// This includes a FromRawValue method and static properties for each case.
        /// Returns the initializer FromRawValue binds (null when none was emitted) and, when FromRawValue
        /// was refused, why (it is reported skipped with its own marker).
        /// </summary>
        private (MethodDecl? Bound, string? Refusal) EmitRawRepresentableSupport(CSharpWriter csWriter, SwiftWriter swiftWriter, EnumDecl enumDecl, List<EnumCaseDecl> simpleCases, ModuleDecl moduleDecl, ITypeDatabase typeDatabase, string enumTypeName, PInvokeHelperContext? pinvokeHelperContext, bool canCacheCases = false, Dictionary<string, string>? propertyRenames = null, EnumCaseNameMap? caseNameMap = null, ModuleEmissionContext? ctx = null)
        {
            // Every route out of this method — FromRawValue and each case accessor — is backed by an
            // SBW_ @_cdecl wrapper written into swiftWriter, so the whole surface is unemittable the
            // moment that plane is discarded. The caller decides that (and tombstones instead); this
            // pins the contract at the site that would otherwise claim the symbols.
            WrapperValidation.RequireLiveWrapperPlane(
                swiftWriter, $"The RawRepresentable surface of enum '{enumDecl.SwiftTypeName.ModuleQualifiedName}'");

            var rawTypeName = enumDecl.RawValueTypeName!;
            var libPath = typeDatabase.GetLibraryPath(moduleDecl.Name);
            var wrapperLibPath = typeDatabase.AsyncLibraryName ?? libPath;
            // A Character raw value crosses as the String it spells: C# has no Character, and a
            // @_cdecl wrapper cannot take one, so both text raw types share the UTF-8 slice path.
            var isCharacterRawType = rawTypeName == "Character";
            var isStringRawType = rawTypeName == "String" || isCharacterRawType;
            // Per-enum suffix for helper P/Invoke method names to avoid dedup collisions
            // when multiple enums share a PInvokeHelperContext (nested in same generic parent).
            // Uses module-qualified name (e.g., "Mod_Outer_Foo_Status") so same-named enums
            // under different nested paths (Outer.Foo.Status vs Outer.Bar.Status) don't collide.
            var enumPInvokeSuffix = pinvokeHelperContext != null
                ? $"_{enumDecl.SwiftTypeName.ModuleQualifiedName.Replace(".", "_")}"
                : "";

            // Map Swift raw type to C# type
            var csharpRawType = rawTypeName switch
            {
                "Int" => "long",
                "Int8" => "sbyte",
                "Int16" => "short",
                "Int32" => "int",
                "Int64" => "long",
                "UInt" => "ulong",
                "UInt8" => "byte",
                "UInt16" => "ushort",
                "UInt32" => "uint",
                "UInt64" => "ulong",
                "Float" => "float",
                "Double" or "CGFloat" => "double",
                "String" or "Character" => "string",
                _ => rawTypeName // Fall back to the Swift name
            };

            // The init(rawValue:) the wrappers call and FromRawValue binds (FindRawValueInitializer). An
            // enum offering only an unlabeled or inout one emits no simple cases.
            var initRawValueMethod = FindRawValueInitializer(enumDecl);
            if (initRawValueMethod == null)
            {
                _logger.LogWarning($"Enum '{enumTypeName}' is RawRepresentable but init(rawValue:) constructor not found. Skipping simple case emission.");
                foreach (var caseDecl in simpleCases)
                {
                    _logger.LogWarning($"Skipping enum case '{enumTypeName}.{caseDecl.Name}' - init(rawValue:) constructor not found.");
                }
                return (null, null);
            }

            // An enum nested in a generic type has no top-level Swift spelling, so its wrappers take
            // the enum's metadata and the C# side declares them in the generic parent's helper class
            // (a generic C# type cannot hold P/Invokes). The metadata comes from the enum's own
            // accessor, which already threads every witness table the parent's constraints need.
            var viaMetadata = pinvokeHelperContext != null;
            var enumMetadataCall = pinvokeHelperContext != null
                ? $"{pinvokeHelperContext.HelperClassName}.PInvoke_getMetadata(TypeMetadataRequest.Complete, {string.Join(", ", pinvokeHelperContext.GetTypeMetadataAccessorArgumentList())})"
                : "PInvoke_getMetadata()";
            var wrapperMethodName = $"PInvoke_InitWithRawValue_Wrapper{enumPInvokeSuffix}";
            var wrapperCallTarget = pinvokeHelperContext != null
                ? $"{pinvokeHelperContext.HelperClassName}.{wrapperMethodName}"
                : wrapperMethodName;

            // FromRawValue reaches init(rawValue:), directly or through its wrapper, so the wrapper is
            // exported at the initializer's floor merged with the enum's (the initializer can ship
            // after the enum: an inferred OS floor), and FromRawValue refuses below it and advertises it.
            var rawValueFloor = AvailabilityHelpers.MergeAvailabilityFromAncestors(initRawValueMethod.AvailabilityAnnotations, enumDecl);
            // A static fromRawValue(_:) of the enum's own projects to the same C# name; step aside for it.
            var fromRawValueName = GetRawValueHelperNames(enumDecl).From;
            void WriteFromRawValueOpening(string signature)
            {
                AvailabilityAttributeEmitter.EmitSupportedOSPlatformsFromAnnotations(
                    csWriter, rawValueFloor, AvailabilityHelpers.MergeAvailabilityFromAncestors(null, enumDecl));
                csWriter.WriteLine(signature);
                csWriter.WriteLine("{");
                csWriter.Indent++;
                AvailabilityAttributeEmitter.EmitRuntimeAvailabilityGuard(csWriter, rawValueFloor, $"{enumTypeName}.init(rawValue:)");
            }

            // FromRawValue reads Optional<Self> through the stdlib's Optional metadata accessor.
            string OptionalMetadataAccessorCall() => pinvokeHelperContext != null
                ? $"{pinvokeHelperContext.HelperClassName}.PInvokesForSwiftOptional_MetadataAccessor"
                : "PInvokesForSwiftOptional_MetadataAccessor";
            void EmitOptionalMetadataAccessorDeclaration()
            {
                if (pinvokeHelperContext != null)
                {
                    pinvokeHelperContext.AddDeclaration(new PInvokeDeclaration
                    {
                        LibraryPath = "/usr/lib/swift/libswiftCore.dylib",
                        EntryPoint = "$sSqMa",
                        MethodName = "PInvokesForSwiftOptional_MetadataAccessor",
                        ReturnType = "TypeMetadata",
                        ParametersString = "TypeMetadataRequest request, TypeMetadata typeMetadata",
                        IsAsync = false,
                        CallingConvention = PInvokeCallingConvention.Swift,
                        EmissionContext = ctx
                    });
                    return;
                }
                // An initializer's failable factory in the same class may declare it too.
                if (ctx?.TryAddOptionalMetadataAccessorPInvoke(enumDecl.SwiftTypeName.ToString()) == false)
                    return;
                csWriter.WriteLine("// SwiftOptional metadata accessor from Swift stdlib");
                PInvokeEmitHelper.EmitDeclaration(csWriter, new PInvokeEmissionInfo
                {
                    LibraryPath = "/usr/lib/swift/libswiftCore.dylib",
                    EntryPoint = "$sSqMa",
                    MethodName = "PInvokesForSwiftOptional_MetadataAccessor",
                    ReturnType = "TypeMetadata",
                    ParametersString = "TypeMetadataRequest request, TypeMetadata typeMetadata",
                    CallingConvention = PInvokeCallingConvention.Swift,
                    EmissionContext = ctx
                });
                csWriter.WriteLine();
            }

            // The SBW_ wrappers below live only in a companion wrapper library. Direct mode compiles
            // none, so it binds init(rawValue:) only where the initializer's own convention can be
            // called and declared, and builds every case from its tag.
            var hasWrapperLibrary = WrapperValidation.IsXCFrameworkMode(typeDatabase);

            // For String raw types, emit Swift wrapper for init(rawValue:) conversion
            string? wrapperSymbol = null;
            string? caseByIndexSymbol = null;
            var sanitizedName = enumDecl.SwiftTypeName.ModuleQualifiedName.Replace(".", "_");
            if (isStringRawType && hasWrapperLibrary)
            {
                // Use full module-qualified name to avoid collisions for same-named nested enums
                // (e.g., Module.Foo.ErrorType and Module.Bar.ErrorType get unique symbols)
                wrapperSymbol = $"SBW_{sanitizedName}_InitWithRawValue";
                EmitStringRawValueSwiftWrapper(swiftWriter, enumDecl, moduleDecl, wrapperSymbol, rawValueFloor, ctx, viaMetadata, isCharacterRawType);
            }
            else if (!isStringRawType && hasWrapperLibrary)
            {
                // Non-frozen blittable enum: emit @_cdecl wrapper for init(rawValue:) to avoid
                // CallConvSwift + SwiftIndirectResult crash on Mono JIT.
                // The wrapper writes Optional<Self> to a caller-provided buffer using Cdecl ABI.
                wrapperSymbol = $"SBW_{sanitizedName}_InitWithRawValue";
                EmitBlittableRawValueSwiftWrapper(swiftWriter, enumDecl, rawTypeName, wrapperSymbol, rawValueFloor, ctx, viaMetadata);
            }

            // Emit the CaseByIndex Swift wrapper when there is a wrapper library to carry it: it
            // constructs each case by name (.seconds, .milliseconds). The ABI JSON carries no raw
            // values, so a case is never looked up by raw value; without the wrapper each case is
            // built from its tag below instead.
            if (hasWrapperLibrary)
            {
                caseByIndexSymbol = $"SBW_{sanitizedName}_CaseByIndex";
                EmitCaseByIndexSwiftWrapper(swiftWriter, enumDecl, simpleCases, caseByIndexSymbol, ctx, viaMetadata);
            }

            // Without a wrapper, FromRawValue binds init(rawValue:) directly, which needs a raw type
            // that crosses by value and a result whose lowering is known: a resilient enum's
            // Optional<Self> comes back indirectly, and a frozen one is read here only as the single
            // byte a payload-free enum of 2 to 255 cases returns. Anything else is refused and
            // reported; the case accessors below do not depend on it.
            var directFromRawValueRefusal = hasWrapperLibrary ? null
                : isStringRawType
                    ? $"init(rawValue:) takes a {rawTypeName}, which crosses only through a @_cdecl wrapper, and direct mode compiles no wrapper library."
                    : enumDecl.IsFrozen && !ReturnsOptionalSelfInOneByte(enumDecl)
                        ? "init(rawValue:) returns Optional<Self> in this frozen enum's own lowering, which is modeled only for a payload-free enum of 2 to 255 cases, and direct mode has no wrapper to return it through memory."
                        : null;
            if (directFromRawValueRefusal != null)
            {
                _logger.LogInformation(
                    "Skipping FromRawValue on enum '{Enum}' — {Reason}", enumDecl.Name, directFromRawValueRefusal);
                ReportCollector.RecordMemberSkipped(
                    BindingItemKind.Method, fromRawValueName, enumDecl, SkipReason.UnsupportedSignature, directFromRawValueRefusal);
                UnsupportedCommentEmitter.EmitMemberSkipped(
                    csWriter, fromRawValueName, BindingItemKind.Method, SkipReason.UnsupportedSignature,
                    directFromRawValueRefusal, containingDecl: enumDecl);
            }
            // Emit FromRawValue method - different implementations for frozen vs non-frozen enums
            // Frozen enums can return directly, non-frozen enums require indirect return via SwiftOptional
            else if (enumDecl.IsFrozen && wrapperSymbol == null)
            {
                // Frozen payload-free enum, no wrapper: init(rawValue:) returns Optional<Self> as one
                // byte (the case, or a spare value for nil), so the import returns a byte, and the
                // Optional's own value witnesses read it.
                csWriter.WriteLine("/// <summary>");
                csWriter.WriteLine($"/// Creates a {XmlDocCommentEmitter.XmlEscape(enumTypeName)} from its raw value.");
                csWriter.WriteLine("/// Returns null if the raw value doesn't correspond to a valid case.");
                csWriter.WriteLine("/// </summary>");
                WriteFromRawValueOpening($"public static unsafe {enumTypeName}? {fromRawValueName}({csharpRawType} rawValue)");
                csWriter.WriteLine($"var enumMetadata = {enumMetadataCall};");
                csWriter.WriteLine($"var optionalMetadata = {OptionalMetadataAccessorCall()}(TypeMetadataRequest.Complete, enumMetadata);");
                var rawInitByteCall = pinvokeHelperContext != null
                    ? $"{pinvokeHelperContext.HelperClassName}.PInvoke_InitWithRawValue{enumPInvokeSuffix}(rawValue, {string.Join(", ", pinvokeHelperContext.GetTypeMetadataAccessorArgumentList())})"
                    : "PInvoke_InitWithRawValue(rawValue)";
                csWriter.WriteLine($"byte optional = {rawInitByteCall};");
                csWriter.WriteLine("// SwiftOptionalCases.None = 1");
                csWriter.WriteLine("if (optionalMetadata.ValueWitnessTable->GetEnumTag(&optional, optionalMetadata) == 1)");
                csWriter.WriteLine("{");
                csWriter.Indent++;
                csWriter.WriteLine("return null;");
                csWriter.Indent--;
                csWriter.WriteLine("}");
                csWriter.WriteLine("IntPtr enumBuffer = (IntPtr)NativeMemory.Alloc(enumMetadata.Size);");
                csWriter.WriteLine("enumMetadata.ValueWitnessTable->InitializeWithCopy((void*)enumBuffer, &optional, enumMetadata);");
                csWriter.WriteLine($"var result = new {enumTypeName}(default(global::System.ValueTuple));");
                csWriter.WriteLine($"result._payload = new SwiftSafeHandle<{enumTypeName}>(enumBuffer);");
                csWriter.WriteLine("return result;");
                csWriter.Indent--;
                csWriter.WriteLine("}");
                csWriter.WriteLine();

                if (pinvokeHelperContext != null)
                {
                    pinvokeHelperContext.AddDeclaration(new PInvokeDeclaration
                    {
                        LibraryPath = libPath,
                        EntryPoint = initRawValueMethod.MangledName,
                        MethodName = $"PInvoke_InitWithRawValue{enumPInvokeSuffix}",
                        ReturnType = "byte",
                        ParametersString = $"{csharpRawType} rawValue",
                        IsAsync = false,
                        MetadataParameters = pinvokeHelperContext.GetTypeMetadataAccessorParameterDeclarations(),
                        CallingConvention = PInvokeCallingConvention.Swift,
                        EmissionContext = ctx
                    });
                }
                else
                {
                    PInvokeEmitHelper.EmitDeclaration(csWriter, new PInvokeEmissionInfo
                    {
                        LibraryPath = libPath,
                        EntryPoint = initRawValueMethod.MangledName,
                        MethodName = "PInvoke_InitWithRawValue",
                        ReturnType = "byte",
                        ParametersString = $"{csharpRawType} rawValue",
                        CallingConvention = PInvokeCallingConvention.Swift,
                        EmissionContext = ctx
                    });
                    csWriter.WriteLine();
                }
                EmitOptionalMetadataAccessorDeclaration();
            }
            else if (enumDecl.IsFrozen)
            {
                // Frozen enum: P/Invoke returns IntPtr directly, null check via IntPtr.Zero
                csWriter.WriteLine("/// <summary>");
                csWriter.WriteLine($"/// Creates a {XmlDocCommentEmitter.XmlEscape(enumTypeName)} from its raw value.");
                csWriter.WriteLine("/// Returns null if the raw value doesn't correspond to a valid case.");
                csWriter.WriteLine("/// </summary>");

                if (isStringRawType)
                {
                    // String raw type: use UTF-8 marshalling via wrapper
                    WriteFromRawValueOpening($"public static unsafe {enumTypeName}? {fromRawValueName}({csharpRawType} rawValue)");
                    csWriter.WriteLine("var utf8Bytes = global::System.Text.Encoding.UTF8.GetBytes(rawValue ?? string.Empty);");
                    csWriter.WriteLine("fixed (byte* utf8Ptr = utf8Bytes)");
                    csWriter.WriteLine("{");
                    csWriter.Indent++;
                    csWriter.WriteLine("var slice = new Utf8Slice { Ptr = (IntPtr)utf8Ptr, Len = (nint)utf8Bytes.Length };");
                    csWriter.WriteLine(viaMetadata
                        ? $"IntPtr resultPtr = {wrapperCallTarget}((IntPtr)(&slice), {enumMetadataCall}.Handle);"
                        : $"IntPtr resultPtr = {wrapperCallTarget}((IntPtr)(&slice));");
                    csWriter.WriteLine("if (resultPtr == IntPtr.Zero)");
                    csWriter.WriteLine("{");
                    csWriter.Indent++;
                    csWriter.WriteLine("return null;");
                    csWriter.Indent--;
                    csWriter.WriteLine("}");
                    csWriter.WriteLine($"var result = new {enumTypeName}(default(global::System.ValueTuple));");
                    csWriter.WriteLine($"result._payload = new SwiftSafeHandle<{enumTypeName}>(resultPtr);");
                    csWriter.WriteLine("return result;");
                    csWriter.Indent--;
                    csWriter.WriteLine("}");
                    csWriter.Indent--;
                    csWriter.WriteLine("}");
                    csWriter.WriteLine();

                    // P/Invoke for the Swift wrapper (not the original init)
                    EmitRawRepWrapperDeclaration(csWriter, pinvokeHelperContext, wrapperLibPath, wrapperSymbol!, wrapperMethodName,
                        "IntPtr", "IntPtr slicePtr");
                }
                else
                {
                    // Blittable raw type: direct P/Invoke
                    WriteFromRawValueOpening($"public static {enumTypeName}? {fromRawValueName}({csharpRawType} rawValue)");
                    // The wrapper returns a heap copy of the case or nil, as the String branch does.
                    // (The direct init returns Optional<Self> in the enum's own lowering, never a
                    // pointer; that route is the byte-returning branch above.)
                    var rawInitCall = viaMetadata
                        ? $"{wrapperCallTarget}(rawValue, {enumMetadataCall}.Handle)"
                        : $"{wrapperCallTarget}(rawValue)";
                    csWriter.WriteLine($"IntPtr resultPtr = {rawInitCall};");
                    csWriter.WriteLine("if (resultPtr == IntPtr.Zero)");
                    csWriter.WriteLine("{");
                    csWriter.Indent++;
                    csWriter.WriteLine("return null;");
                    csWriter.Indent--;
                    csWriter.WriteLine("}");
                    csWriter.WriteLine($"var result = new {enumTypeName}(default(global::System.ValueTuple));");
                    csWriter.WriteLine($"result._payload = new SwiftSafeHandle<{enumTypeName}>(resultPtr);");
                    csWriter.WriteLine("return result;");
                    csWriter.Indent--;
                    csWriter.WriteLine("}");
                    csWriter.WriteLine();

                    EmitRawRepWrapperDeclaration(csWriter, pinvokeHelperContext, wrapperLibPath, wrapperSymbol!, wrapperMethodName,
                        "IntPtr", $"{csharpRawType} rawValue");
                }
            }
            else
            {
                // Non-frozen enum: failable initializer returns Optional<Self> via indirect return
                // We allocate buffer for SwiftOptional<EnumType>, call P/Invoke, then check the tag
                csWriter.WriteLine("/// <summary>");
                csWriter.WriteLine($"/// Creates a {XmlDocCommentEmitter.XmlEscape(enumTypeName)} from its raw value.");
                csWriter.WriteLine("/// Returns null if the raw value doesn't correspond to a valid case.");
                csWriter.WriteLine("/// </summary>");
                WriteFromRawValueOpening($"public static unsafe {enumTypeName}? {fromRawValueName}({csharpRawType} rawValue)");

                // Get metadata for the enum type and SwiftOptional<EnumType>.
                // The metadata accessor PInvoke takes PWT args for any
                // protocol-constrained generic params.
                csWriter.WriteLine("// Get metadata for the enum type");
                csWriter.WriteLine($"var enumMetadata = {enumMetadataCall};");
                csWriter.WriteLine();
                csWriter.WriteLine("// Get metadata for SwiftOptional<EnumType>");
                csWriter.WriteLine($"var optionalMetadata = {OptionalMetadataAccessorCall()}(");
                csWriter.Indent++;
                csWriter.WriteLine("TypeMetadataRequest.Complete, enumMetadata);");
                csWriter.Indent--;
                csWriter.WriteLine();

                // Allocate buffer for optional result
                csWriter.WriteLine("// Allocate buffer for SwiftOptional<EnumType> result");
                csWriter.WriteLine("void* resultBuffer = NativeMemory.AllocZeroed(optionalMetadata.Size);");
                csWriter.WriteLine("bool resultInitialized = false;");
                csWriter.WriteLine("try");
                csWriter.WriteLine("{");
                csWriter.Indent++;

                // Call P/Invoke with indirect result - different for String vs blittable
                csWriter.WriteLine("// Call the failable initializer with indirect result");

                if (isStringRawType)
                {
                    // String raw type: encode to UTF-8 and use wrapper
                    csWriter.WriteLine("var utf8Bytes = global::System.Text.Encoding.UTF8.GetBytes(rawValue ?? string.Empty);");
                    csWriter.WriteLine("fixed (byte* utf8Ptr = utf8Bytes)");
                    csWriter.WriteLine("{");
                    csWriter.Indent++;
                    csWriter.WriteLine("var slice = new Utf8Slice { Ptr = (IntPtr)utf8Ptr, Len = (nint)utf8Bytes.Length };");
                    csWriter.WriteLine(viaMetadata
                        ? $"{wrapperCallTarget}((IntPtr)resultBuffer, (IntPtr)(&slice), enumMetadata.Handle);"
                        : $"{wrapperCallTarget}((IntPtr)resultBuffer, (IntPtr)(&slice));");
                    csWriter.Indent--;
                    csWriter.WriteLine("}");
                }
                else if (wrapperSymbol != null)
                {
                    // Blittable raw type with @_cdecl wrapper: Cdecl ABI, IntPtr result buffer
                    csWriter.WriteLine(viaMetadata
                        ? $"{wrapperCallTarget}((IntPtr)resultBuffer, rawValue, enumMetadata.Handle);"
                        : $"{wrapperCallTarget}((IntPtr)resultBuffer, rawValue);");
                }
                else
                {
                    // Blittable raw type: direct P/Invoke (fallback when there is no wrapper lib)
                    csWriter.WriteLine("var swiftIndirectResult = new SwiftIndirectResult(resultBuffer);");
                    var rawInitIndirectCall = pinvokeHelperContext != null
                        ? $"{pinvokeHelperContext.HelperClassName}.PInvoke_InitWithRawValue{enumPInvokeSuffix}(swiftIndirectResult, rawValue, {string.Join(", ", pinvokeHelperContext.GetTypeMetadataAccessorArgumentList())})"
                        : "PInvoke_InitWithRawValue(swiftIndirectResult, rawValue)";
                    csWriter.WriteLine($"{rawInitIndirectCall};");
                }

                csWriter.WriteLine();

                // All three native init(rawValue:) routes are nonthrowing. Only a returned
                // call initializes Optional<Self>; conversion/import failures leave raw storage.
                csWriter.WriteLine("resultInitialized = true;");

                // Check if Some or None via enum tag
                csWriter.WriteLine("// Check if result is Some (tag 0) or None (tag 1)");
                csWriter.WriteLine("uint tag = optionalMetadata.ValueWitnessTable->GetEnumTag((byte*)resultBuffer, optionalMetadata);");
                csWriter.WriteLine();
                csWriter.WriteLine("// SwiftOptionalCases.None = 1");
                csWriter.WriteLine("if (tag == 1)");
                csWriter.WriteLine("{");
                csWriter.Indent++;
                csWriter.WriteLine("return null;");
                csWriter.Indent--;
                csWriter.WriteLine("}");
                csWriter.WriteLine();

                // Extract enum payload (it's at the start of the optional buffer)
                csWriter.WriteLine("// Extract the enum value from the optional's payload");
                csWriter.WriteLine("IntPtr enumBuffer = (IntPtr)NativeMemory.Alloc(enumMetadata.Size);");
                csWriter.WriteLine("enumMetadata.ValueWitnessTable->InitializeWithCopy((void*)enumBuffer, resultBuffer, enumMetadata);");
                csWriter.WriteLine();
                csWriter.WriteLine($"var result = new {enumTypeName}(default(global::System.ValueTuple));");
                csWriter.WriteLine($"result._payload = new SwiftSafeHandle<{enumTypeName}>(enumBuffer);");
                csWriter.WriteLine("return result;");

                csWriter.Indent--;
                csWriter.WriteLine("}");
                csWriter.WriteLine("finally");
                csWriter.WriteLine("{");
                csWriter.Indent++;
                csWriter.WriteLine("// Clean up the optional buffer");
                csWriter.WriteLine("if (resultInitialized)");
                csWriter.Indent++;
                csWriter.WriteLine("optionalMetadata.ValueWitnessTable->Destroy(resultBuffer, optionalMetadata);");
                csWriter.Indent--;
                csWriter.WriteLine("NativeMemory.Free(resultBuffer);");
                csWriter.Indent--;
                csWriter.WriteLine("}");

                csWriter.Indent--;
                csWriter.WriteLine("}");
                csWriter.WriteLine();

                // Emit P/Invoke for init(rawValue:)
                if (isStringRawType)
                {
                    // String raw type: P/Invoke for the Swift wrapper
                    EmitRawRepWrapperDeclaration(csWriter, pinvokeHelperContext, wrapperLibPath, wrapperSymbol!, wrapperMethodName,
                        "void", "IntPtr resultPtr, IntPtr slicePtr");
                }
                else if (wrapperSymbol != null)
                {
                    // Blittable raw type with @_cdecl wrapper: Cdecl P/Invoke targeting wrapper
                    EmitRawRepWrapperDeclaration(csWriter, pinvokeHelperContext, wrapperLibPath, wrapperSymbol, wrapperMethodName,
                        "void", $"IntPtr resultPtr, {csharpRawType} rawValue");
                }
                else if (pinvokeHelperContext != null)
                {
                    pinvokeHelperContext.AddDeclaration(new PInvokeDeclaration
                    {
                        LibraryPath = libPath,
                        EntryPoint = initRawValueMethod.MangledName,
                        MethodName = $"PInvoke_InitWithRawValue{enumPInvokeSuffix}",
                        ReturnType = "void",
                        ParametersString = $"SwiftIndirectResult result, {csharpRawType} rawValue",
                        IsAsync = false,
                        MetadataParameters = pinvokeHelperContext.GetTypeMetadataAccessorParameterDeclarations(),
                        CallingConvention = PInvokeCallingConvention.Swift,
                        EmissionContext = ctx
                    });
                }
                else
                {
                    PInvokeEmitHelper.EmitDeclaration(csWriter, new PInvokeEmissionInfo
                    {
                        LibraryPath = libPath,
                        EntryPoint = initRawValueMethod.MangledName,
                        MethodName = "PInvoke_InitWithRawValue",
                        ReturnType = "void",
                        ParametersString = $"SwiftIndirectResult result, {csharpRawType} rawValue",
                        CallingConvention = PInvokeCallingConvention.Swift,
                        EmissionContext = ctx
                    });
                    csWriter.WriteLine();
                }

                EmitOptionalMetadataAccessorDeclaration();
            }

            // Emit CaseByIndex P/Invoke for enums with a wrapper library
            // (allows constructing cases by index without knowing raw values)
            if (caseByIndexSymbol != null)
            {
                if (pinvokeHelperContext != null)
                {
                    pinvokeHelperContext.AddDeclaration(new PInvokeDeclaration
                    {
                        LibraryPath = wrapperLibPath,
                        EntryPoint = caseByIndexSymbol,
                        MethodName = $"PInvoke_CaseByIndex{enumPInvokeSuffix}",
                        ReturnType = "IntPtr",
                        ParametersString = "nint index, IntPtr enumMetadata",
                        IsAsync = false
                    });
                }
                else
                {
                    csWriter.WriteLine($"[global::System.Runtime.InteropServices.LibraryImport(\"{wrapperLibPath}\", EntryPoint = \"{caseByIndexSymbol}\")]");
                    csWriter.WriteLine("private static partial IntPtr PInvoke_CaseByIndex(nint index);");
                    csWriter.WriteLine();
                }
            }

            // Emit a static property for each simple case: through the CaseByIndex wrapper when there
            // is one, from the case's tag otherwise.
            for (int i = 0; i < simpleCases.Count; i++)
            {
                var caseDecl = simpleCases[i];
                // Skip @_spi-protected cases — inaccessible from external code.
                // The CaseByIndex Swift wrapper also traps on these indices.
                if (caseDecl.IsSpiProtected)
                    continue;
                var caseName = caseDecl.Name;
                var capitalizedName = NameProvider.GetFinalMemberName(
                    NameProvider.GetCaseName(caseDecl, caseNameMap), propertyRenames);
                var fieldName = caseName;

                // For enums with CaseByIndex wrapper: construct cases by index.
                if (caseByIndexSymbol != null)
                {
                    var caseByIndexCall = pinvokeHelperContext != null
                        ? $"{pinvokeHelperContext.HelperClassName}.PInvoke_CaseByIndex{enumPInvokeSuffix}({i}, {enumMetadataCall}.Handle)"
                        : $"PInvoke_CaseByIndex({i})";

                    if (canCacheCases)
                    {
                        csWriter.WriteLine($"private static readonly Lazy<{enumTypeName}> _lazy_{fieldName} = new(() =>");
                        csWriter.WriteLine("{");
                        csWriter.Indent++;
                        csWriter.WriteLine($"IntPtr ptr = {caseByIndexCall};");
                        csWriter.WriteLine($"var result = new {enumTypeName}(default(global::System.ValueTuple));");
                        csWriter.WriteLine($"result._payload = new SwiftSafeHandle<{enumTypeName}>(ptr);");
                        csWriter.WriteLine("result._isCachedSingleton = true;");
                        csWriter.WriteLine("return result;");
                        csWriter.Indent--;
                        csWriter.WriteLine("});");

                        csWriter.WriteLine("/// <summary>");
                        csWriter.WriteLine($"/// Gets the '{caseName}' case of {XmlDocCommentEmitter.XmlEscape(enumTypeName)}.");
                        csWriter.WriteLine("/// </summary>");
                        csWriter.WriteLine("/// <remarks>Cached singleton instance — does not require disposal.</remarks>");
                        EmitCachedCaseAccessor(csWriter, caseDecl, enumDecl, enumTypeName, capitalizedName, fieldName);
                        csWriter.WriteLine();
                    }
                    else
                    {
                        csWriter.WriteLine("/// <summary>");
                        csWriter.WriteLine($"/// Gets the '{caseName}' case of {XmlDocCommentEmitter.XmlEscape(enumTypeName)}.");
                        csWriter.WriteLine("/// </summary>");
                        AvailabilityAttributeEmitter.EmitAvailabilityAttributes(csWriter, caseDecl, parentDecl: enumDecl);
                        csWriter.WriteLine($"public static {enumTypeName} {capitalizedName}");
                        csWriter.WriteLine("{");
                        csWriter.Indent++;
                        csWriter.WriteLine("get");
                        csWriter.WriteLine("{");
                        csWriter.Indent++;
                        EmitCaseAccessorGuard(csWriter, caseDecl, enumDecl, $"{enumTypeName}.{capitalizedName}");
                        csWriter.WriteLine($"IntPtr ptr = {caseByIndexCall};");
                        csWriter.WriteLine($"var result = new {enumTypeName}(default(global::System.ValueTuple));");
                        csWriter.WriteLine($"result._payload = new SwiftSafeHandle<{enumTypeName}>(ptr);");
                        csWriter.WriteLine("return result;");
                        csWriter.Indent--;
                        csWriter.WriteLine("}");
                        csWriter.Indent--;
                        csWriter.WriteLine("}");
                        csWriter.WriteLine();
                    }
                    // The accessor is public surface bound to the CaseByIndex wrapper, so the
                    // manifest lists it like any property with a symbol.
                    ctx?.RecordApiManifestEntry(
                        ModuleEmissionContext.BuildPropertyApiManifestKey(enumDecl, capitalizedName, typeDatabase),
                        caseByIndexSymbol);
                    continue;
                }

                // No wrapper: build the case from its tag, as a payload-free enum without a raw
                // value does. The ABI JSON carries no raw values, so the case's ordinal is not one.
                // An @objc enum is stored as its raw value and its metadata carries no enum value
                // witnesses to inject a tag with, so without the wrapper its cases are refused.
                if (enumDecl.IsObjC)
                {
                    const string objcCaseRefusal =
                        "an @objc enum is stored as its raw value, which the ABI JSON does not carry, and its value witnesses cannot build a case from a tag; direct mode has no wrapper to construct the case by name.";
                    ReportCollector.RecordMemberSkipped(
                        BindingItemKind.Property, capitalizedName, enumDecl, SkipReason.UnsupportedSignature, objcCaseRefusal);
                    UnsupportedCommentEmitter.EmitMemberSkipped(
                        csWriter, capitalizedName, BindingItemKind.Property, SkipReason.UnsupportedSignature,
                        objcCaseRefusal, containingDecl: enumDecl);
                    continue;
                }
                EmitSimpleCaseFromTag(csWriter, enumDecl, caseDecl, enumTypeName, canCacheCases, propertyRenames, caseNameMap);
            }

            // FromRawValue is public surface bound to the initializer's wrapper (or the initializer
            // itself when there is none), so the manifest lists it like any member with a symbol.
            if (directFromRawValueRefusal == null)
                ctx?.RecordApiManifestEntry(
                    ModuleEmissionContext.BuildApiManifestKey(enumDecl, fromRawValueName, $"({csharpRawType})", typeDatabase),
                    wrapperSymbol ?? initRawValueMethod.MangledName);

            return (directFromRawValueRefusal == null ? initRawValueMethod : null, directFromRawValueRefusal);
        }

        /// <summary>
        /// Whether a frozen enum's <c>init(rawValue:)</c> returns <c>Optional&lt;Self&gt;</c> as one
        /// byte: a payload-free, non-<c>@objc</c> enum of 2 to 255 cases is one byte, and its
        /// Optional folds <c>nil</c> into a spare value of that byte. (A one-case enum is never bound
        /// as a class; 256 cases leave no spare value; an <c>@objc</c> enum is its raw integer.)
        /// </summary>
        private static bool ReturnsOptionalSelfInOneByte(EnumDecl enumDecl) =>
            enumDecl is { IsFrozen: true, IsObjC: false }
            && enumDecl.Cases.Count is > 1 and < 256
            && enumDecl.Cases.All(c => !c.HasAssociatedValues);

        /// <summary>
        /// Declares the C# side of a RawRepresentable @_cdecl wrapper: in the enum's own class, or in
        /// the generic parent's helper class with the trailing enum-metadata argument the
        /// metadata-dispatched Swift wrapper takes.
        /// </summary>
        private static void EmitRawRepWrapperDeclaration(CSharpWriter csWriter, PInvokeHelperContext? pinvokeHelperContext,
            string wrapperLibPath, string wrapperSymbol, string methodName, string returnType, string parameters)
        {
            if (pinvokeHelperContext != null)
            {
                pinvokeHelperContext.AddDeclaration(new PInvokeDeclaration
                {
                    LibraryPath = wrapperLibPath,
                    EntryPoint = wrapperSymbol,
                    MethodName = methodName,
                    ReturnType = returnType,
                    ParametersString = $"{parameters}, IntPtr enumMetadata",
                    IsAsync = false
                });
                return;
            }

            PInvokeEmitHelper.EmitDeclaration(csWriter, new PInvokeEmissionInfo
            {
                LibraryPath = wrapperLibPath,
                EntryPoint = wrapperSymbol,
                MethodName = methodName,
                ReturnType = returnType,
                ParametersString = parameters
            });
            csWriter.WriteLine();
        }

        /// <summary>
        /// Emits the Swift wrapper function for String-based enum init(rawValue:).
        /// The wrapper accepts SBW_Utf8Slice, decodes to String, and calls the real init.
        /// </summary>
        /// <param name="viaMetadata">
        /// The enum is nested in a generic type, so no top-level Swift spelling names it without
        /// generic arguments. The wrapper then takes the enum's metadata as a trailing argument and
        /// runs its body in an extension of the enum, where <c>Self</c> is the instantiation the
        /// caller's metadata selected (see <see cref="EmitMetadataDispatchedRawRepWrapper"/>).
        /// </param>
        /// <param name="availability">The initializer's floor merged with the enum's and its ancestors':
        /// @_cdecl wrappers are top-level functions and don't inherit enclosing type availability.</param>
        private void EmitStringRawValueSwiftWrapper(SwiftWriter swiftWriter, EnumDecl enumDecl, ModuleDecl moduleDecl, string wrapperSymbol, IReadOnlyList<AvailabilityAnnotation>? availability, ModuleEmissionContext? ctx = null, bool viaMetadata = false, bool characterRawValue = false)
        {
            ctx ??= ModuleEmissionContext.CreateImplicitFallback();
            // RawRep wrappers live in a dedicated `_enum_raw_rep` bucket — no other emitter writes to it. One init(rawValue:) wrapper per enum, keyed by symbol name.
            if (!ctx.TryAddEnumRawRepWrapperSymbol(wrapperSymbol, DeclIdFactory.ForType(enumDecl)))
            {
                return;
            }

            // Use the full module-qualified name for nested enums (e.g., Module.ParentClass.NestedEnum)
            var enumFullName = viaMetadata ? "Self" : enumDecl.SwiftTypeName.ModuleQualifiedName;

            // Emit SBW_Utf8Slice struct if not already done for this module
            Utf8SliceEmitter.EmitIfNeeded(swiftWriter, ctx);

            const string decodeSlice = """
                let slice = slicePtr.load(as: SBW_Utf8Slice.self)
                let str: Swift.String
                if slice.len > 0 {
                    str = Swift.String(unsafeUninitializedCapacity: slice.len) { buf in
                        Swift.UnsafeMutableRawPointer(buf.baseAddress!).copyMemory(from: slice.ptr, byteCount: slice.len)
                        return slice.len
                    }
                } else {
                    str = ""
                }
                """;

            // A Character raw value arrives as its String; one that is not exactly one grapheme names no
            // case (Character(_:) would trap on it), so it fails like any other unknown raw value.
            var rawValueExpr = characterRawValue ? "Swift.Character(str)" : "str";
            var rawValueGuard = characterRawValue ? "str.count == 1, " : "";

            // Determine if enum is frozen (affects return style)
            if (enumDecl.IsFrozen)
            {
                // Frozen enum: return Optional pointer directly
                // Returns nil (NULL) if rawValue is invalid
                var body = $$"""
                    {{decodeSlice}}
                    guard {{rawValueGuard}}let result = {{enumFullName}}(rawValue: {{rawValueExpr}}) else {
                        return nil
                    }
                    let ptr = Swift.UnsafeMutablePointer<{{enumFullName}}>.allocate(capacity: 1)
                    ptr.initialize(to: result)
                    return Swift.UnsafeMutableRawPointer(ptr)
                    """;
                EmitRawRepWrapper(swiftWriter, enumDecl, wrapperSymbol, availability, viaMetadata,
                    ["_ slicePtr: Swift.UnsafeRawPointer"], " -> Swift.UnsafeMutableRawPointer?", body);
            }
            else
            {
                // Non-frozen enum: write result to indirect return buffer
                // The caller provides the buffer for Optional<EnumType>
                // Use withUnsafePointer + copyMemory instead of storeBytes to avoid
                // BitwiseCopyable requirement (Swift 6+) for Swift.Optional<Enum> with String raw values
                var body = $$"""
                    {{decodeSlice}}
                    let result: {{enumFullName}}? = {{(characterRawValue ? $"str.count == 1 ? {enumFullName}(rawValue: {rawValueExpr}) : nil" : $"{enumFullName}(rawValue: str)")}}
                    Swift.withUnsafePointer(to: result) { _srcPtr in
                        resultPtr.copyMemory(from: Swift.UnsafeRawPointer(_srcPtr), byteCount: Swift.MemoryLayout<{{enumFullName}}?>.size)
                    }
                    """;
                EmitRawRepWrapper(swiftWriter, enumDecl, wrapperSymbol, availability, viaMetadata,
                    ["_ resultPtr: Swift.UnsafeMutableRawPointer", "_ slicePtr: Swift.UnsafeRawPointer"], "", body);
            }
        }

        /// <summary>Whether <paramref name="parameter"/> is labeled <c>rawValue:</c> and passed by value, as the wrappers pass it.</summary>
        private static bool IsLabeledByValue(ArgumentDecl parameter) => parameter.Name == "rawValue" && !parameter.IsInOut;

        /// <summary>
        /// Whether <paramref name="spec"/> is the enum's raw type, <paramref name="rawTypeName"/> as
        /// <see cref="EnumDecl.RawValueTypeName"/> spells it (a standard-library name without its
        /// <c>Swift.</c> prefix, any other unqualified).
        /// </summary>
        private static bool NamesRawType(TypeSpec? spec, string rawTypeName) =>
            spec is NamedTypeSpec named
            && (named.Name == rawTypeName
                || named.Name == TypeSpecHelpers.QualifyStdlibScalarName(rawTypeName)
                || (rawTypeName == "CGFloat" && named.Name is "CoreGraphics.CGFloat" or "CoreFoundation.CGFloat" or "Foundation.CGFloat"));

        /// <summary>
        /// Emits a @_cdecl Swift wrapper for blittable enum init(rawValue:). A non-frozen enum's
        /// wrapper writes Optional&lt;Self&gt; to a caller-provided buffer; a frozen enum's returns a
        /// heap copy of the case or nil. Both avoid avoiding CallConvSwift + SwiftIndirectResult
        /// which crashes on Mono JIT.
        /// </summary>
        private void EmitBlittableRawValueSwiftWrapper(SwiftWriter swiftWriter, EnumDecl enumDecl, string rawTypeName, string wrapperSymbol, IReadOnlyList<AvailabilityAnnotation>? availability, ModuleEmissionContext? ctx = null, bool viaMetadata = false)
        {
            ctx ??= ModuleEmissionContext.CreateImplicitFallback();
            // RawRep wrappers live in a dedicated `_enum_raw_rep` bucket — no other emitter writes to it. One init(rawValue:) wrapper per enum, keyed by symbol name.
            if (!ctx.TryAddEnumRawRepWrapperSymbol(wrapperSymbol, DeclIdFactory.ForType(enumDecl)))
                return;

            var enumFullName = viaMetadata ? "Self" : enumDecl.SwiftTypeName.ModuleQualifiedName;

            var rawParam = $"_ rawValue: {TypeSpecHelpers.QualifyStdlibScalarName(rawTypeName)}";
            if (enumDecl.IsFrozen)
            {
                // Frozen enum: return a heap copy of the case, or nil, so C# reads a pointer
                // whatever the enum's own Optional lowering is.
                var frozenBody = $$"""
                    guard let result = {{enumFullName}}(rawValue: rawValue) else {
                        return nil
                    }
                    let ptr = Swift.UnsafeMutablePointer<{{enumFullName}}>.allocate(capacity: 1)
                    ptr.initialize(to: result)
                    return Swift.UnsafeMutableRawPointer(ptr)
                    """;
                EmitRawRepWrapper(swiftWriter, enumDecl, wrapperSymbol, availability, viaMetadata,
                    [rawParam], " -> Swift.UnsafeMutableRawPointer?", frozenBody);
                return;
            }

            var body = $$"""
                let result: {{enumFullName}}? = {{enumFullName}}(rawValue: rawValue)
                Swift.withUnsafePointer(to: result) { _srcPtr in
                    resultPtr.copyMemory(from: Swift.UnsafeRawPointer(_srcPtr), byteCount: Swift.MemoryLayout<{{enumFullName}}?>.size)
                }
                """;
            EmitRawRepWrapper(swiftWriter, enumDecl, wrapperSymbol, availability, viaMetadata,
                ["_ resultPtr: Swift.UnsafeMutableRawPointer", rawParam], "", body);
        }

        /// <summary>
        /// Emits a Swift wrapper that constructs a String enum case by its index.
        /// This avoids the ABI JSON limitation where actual raw values are unknown —
        /// cases are constructed directly (e.g., .ok, .notFound) rather than through init(rawValue:).
        /// </summary>
        private void EmitCaseByIndexSwiftWrapper(SwiftWriter swiftWriter, EnumDecl enumDecl, List<EnumCaseDecl> simpleCases, string caseByIndexSymbol, ModuleEmissionContext? ctx = null, bool viaMetadata = false)
        {
            ctx ??= ModuleEmissionContext.CreateImplicitFallback();
            // RawRep wrappers live in a dedicated `_enum_raw_rep` bucket — no other emitter writes to it. One case-by-index wrapper per enum, keyed by symbol name.
            if (!ctx.TryAddEnumRawRepWrapperSymbol(caseByIndexSymbol, DeclIdFactory.ForType(enumDecl)))
                return;

            var enumFullName = viaMetadata ? "Self" : enumDecl.SwiftTypeName.ModuleQualifiedName;
            // Walk every case's @available so cases added in newer SDKs (e.g.
            // ModelDebugOptionsComponent.VisualizationMode.clearcoatNormal at iOS 18 in an
            // iOS 14 enum) lift the wrapper's floor — referencing them under the enum's
            // own iOS 14 floor is a swiftc availability error.
            List<AvailabilityAnnotation>? caseAnnotations = null;
            foreach (var simpleCase in simpleCases)
            {
                if (simpleCase.AvailabilityAnnotations is { Count: > 0 } caseAvail)
                {
                    caseAnnotations ??= new List<AvailabilityAnnotation>();
                    caseAnnotations.AddRange(caseAvail);
                }
            }
            var availability = WrapperEmitterHelpers.MergeAvailability(caseAnnotations, enumDecl);

            var sb = new System.Text.StringBuilder();
            sb.AppendLine($"let value: {enumFullName}");
            sb.AppendLine("switch index {");
            for (int i = 0; i < simpleCases.Count; i++)
            {
                // Skip @_spi-protected cases — inaccessible without @_spi import
                if (simpleCases[i].IsSpiProtected)
                {
                    sb.AppendLine($"case {i}: Swift.fatalError(\"[SwiftBindings] Case at index \\({i}) is @_spi protected\")");
                    continue;
                }
                sb.AppendLine($"case {i}: value = .{simpleCases[i].Name}");
            }
            sb.AppendLine($"default: Swift.fatalError(\"[SwiftBindings] Invalid case index \\(index) for {enumDecl.SwiftTypeName.ModuleQualifiedName}\")");
            sb.AppendLine("}");
            sb.AppendLine($"let ptr = Swift.UnsafeMutablePointer<{enumFullName}>.allocate(capacity: 1)");
            sb.AppendLine("ptr.initialize(to: value)");
            sb.Append("return Swift.UnsafeMutableRawPointer(ptr)");

            EmitRawRepWrapper(swiftWriter, enumDecl, caseByIndexSymbol, availability, viaMetadata,
                ["_ index: Swift.Int"], " -> Swift.UnsafeMutableRawPointer", sb.ToString());
        }

        /// <summary>
        /// Writes one RawRepresentable @_cdecl wrapper: directly when the enum has a top-level
        /// Swift spelling, through <see cref="EmitMetadataDispatchedRawRepWrapper"/> when it does not.
        /// </summary>
        private static void EmitRawRepWrapper(SwiftWriter swiftWriter, EnumDecl enumDecl, string symbol,
            IReadOnlyList<AvailabilityAnnotation>? availability, bool viaMetadata,
            IReadOnlyList<string> cdeclParams, string returnClause, string body)
        {
            if (viaMetadata)
            {
                EmitMetadataDispatchedRawRepWrapper(swiftWriter, enumDecl, symbol, availability, cdeclParams, returnClause, body);
                return;
            }

            WrapperEmitterHelpers.EmitSwiftAvailability(swiftWriter, availability);
            swiftWriter.WriteLine($"@_cdecl(\"{symbol}\")");
            swiftWriter.WriteLine($"public func {symbol}({string.Join(", ", cdeclParams)}){returnClause} {{");
            swiftWriter.Indent++;
            swiftWriter.WriteLines(body);
            swiftWriter.Indent--;
            swiftWriter.WriteLine("}");
            swiftWriter.WriteLine();
        }

        /// <summary>
        /// Writes a RawRepresentable wrapper for an enum nested in a generic type. A top-level
        /// function cannot spell <c>Module.Box.Kind</c> without the parent's generic arguments, and
        /// a constrained extension's nested enum (<c>extension Box where T: P { enum Kind }</c>)
        /// cannot be spelled at all without a conforming argument. So the body moves into an
        /// extension of the enum behind a private static requirement, where <c>Self</c> is the
        /// instantiation; the @_cdecl entry point takes the enum's complete metadata as its last
        /// argument and dispatches through the requirement. The caller already holds that metadata
        /// (it resolves it, with every witness table the parent's constraints need, through the
        /// enum's metadata accessor), so the wrapper takes no generic arguments of its own.
        /// </summary>
        private static void EmitMetadataDispatchedRawRepWrapper(SwiftWriter swiftWriter, EnumDecl enumDecl, string symbol,
            IReadOnlyList<AvailabilityAnnotation>? availability, IReadOnlyList<string> cdeclParams, string returnClause, string body)
        {
            var hash = EmitterUtility.DeterministicHash8(symbol);
            var protocolName = $"_SBW_RR_{hash}";
            var methodName = $"_sbw_rr_{hash}";
            var availPrefix = WrapperEmitterHelpers.BuildAvailabilityHeredocPrefix(availability, "");
            // The protocol and its conformance carry no @_cdecl symbol; the anchor attributes a
            // compile failure inside either to the enum, as the generic property getters do.
            var originAnchor = OriginAnchorEmitter.LineForWrapper(enumDecl);
            var paramList = string.Join(", ", cdeclParams);
            var callArgs = string.Join(", ", cdeclParams.Select(p => p.Split(':')[0].Trim().Split(' ')[^1]));
            var indentedBody = string.Join("\n        ", body.Split('\n'));

            swiftWriter.WriteLines($$"""
                {{originAnchor}}
                {{availPrefix}}private protocol {{protocolName}}{{WrapperEmitterHelpers.DispatchProtocolCopyability(enumDecl)}} {
                    static func {{methodName}}({{paramList}}){{returnClause}}
                }
                {{originAnchor}}
                {{availPrefix}}extension {{enumDecl.SwiftTypeName.ModuleQualifiedName}}: {{protocolName}} {
                    static func {{methodName}}({{paramList}}){{returnClause}} {
                        {{indentedBody}}
                    }
                }
                """);
            WrapperEmitterHelpers.EmitSwiftAvailability(swiftWriter, availability);
            swiftWriter.WriteLines($$"""
                @_cdecl("{{symbol}}")
                public func {{symbol}}({{paramList}}, _ _enumMetadata: Swift.UnsafeRawPointer){{returnClause}} {
                    let _metatype = Swift.unsafeBitCast(_enumMetadata, to: Any.Type.self) as! any {{protocolName}}.Type
                    return _metatype.{{methodName}}({{callArgs}})
                }

                """);
        }

        // Utf8Slice struct is now shared at module level (emitted by ModuleHandler).
    }
}
