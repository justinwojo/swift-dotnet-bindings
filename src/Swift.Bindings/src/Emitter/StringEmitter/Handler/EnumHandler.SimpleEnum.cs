// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System.CodeDom.Compiler;
using Microsoft.Extensions.Logging;

namespace BindingsGeneration
{
    public partial class EnumHandler
    {
        /// <summary>
        /// Maps a Swift raw value type name to the corresponding C# enum underlying type.
        /// </summary>
        internal static string GetCSharpEnumUnderlyingType(string? rawValueTypeName)
        {
            // Accept BOTH the module-qualified ("Swift.Int64") and unqualified ("Int64") raw-value
            // spellings for every known integral type. This must mirror the domain of
            // CdeclParamMapper.GetSwiftRawValueType, which already recognizes both forms — the two
            // helpers describe the SAME value crossing the @_cdecl boundary and must agree on its
            // byte width. If only the unqualified form were handled here, a qualified raw-value name
            // would fall through to 4-byte `int` while the Swift wrapper emitted the true width
            // (e.g. Int64 = 8), corrupting the call frame on any non-arm64-zero-extended path.
            // Pinned by EnumAbiWidthConsistencyTests across the full qualified+unqualified domain.
            return rawValueTypeName switch
            {
                "Swift.Int8" or "Int8" => "sbyte",
                "Swift.UInt8" or "UInt8" => "byte",
                "Swift.Int16" or "Int16" => "short",
                "Swift.UInt16" or "UInt16" => "ushort",
                "Swift.Int32" or "Int32" => "int",
                "Swift.UInt32" or "UInt32" => "uint",
                // Swift.Int and Swift.UInt are platform-width (64-bit on arm64/x86_64).
                // Map to long/ulong to match NSInteger/NSUInteger ABI.
                "Swift.Int64" or "Int64" or "Swift.Int" or "Int" => "long",
                "Swift.UInt64" or "UInt64" or "Swift.UInt" or "UInt" => "ulong",
                // No raw value → int (tag values fit in int for practical enum sizes)
                null or "" => "int",
                _ => "int"
            };
        }

        /// <summary>
        /// Maps a C# enum underlying type to the corresponding Swift scalar type for P/Invoke.
        /// </summary>
        internal static string GetSwiftScalarType(string csUnderlyingType)
        {
            return csUnderlyingType switch
            {
                "sbyte" => "Swift.Int8",
                "byte" => "Swift.UInt8",
                "short" => "Swift.Int16",
                "ushort" => "Swift.UInt16",
                "int" => "Swift.Int32",
                "uint" => "Swift.UInt32",
                "long" => "Swift.Int64",
                "ulong" => "Swift.UInt64",
                _ => "Swift.Int32"
            };
        }

        /// <summary>
        /// Computes the fully qualified C# name for a nested enum by walking up the parent chain.
        /// E.g., for Swift's ImageProcessingOptions.Unit, returns "ImageProcessingOptions.Unit".
        /// </summary>
        private static string GetQualifiedEnumName(EnumDecl enumDecl, ITypeDatabase? typeDatabase = null)
        {
            var parts = new List<string>();
            BaseDecl? current = enumDecl;
            while (current is TypeDecl typeDecl)
            {
                // Use CSharpTypeName leaf if the type was renamed (e.g., nested type collision)
                parts.Add(GenericTypeEmitter.GetTypeNameWithGenerics(typeDecl, typeDatabase));
                current = typeDecl.ParentDecl;
            }
            parts.Reverse();
            return string.Join(".", parts);
        }

        /// <summary>
        /// Computes the flattened extension class name for a nested enum.
        /// E.g., ImageProcessingOptions.Unit → "ImageProcessingOptionsUnitExtensions"
        /// </summary>
        private static string GetFlattenedExtensionClassName(EnumDecl enumDecl, ITypeDatabase? typeDatabase = null)
        {
            var parts = new List<string>();
            BaseDecl? current = enumDecl;
            while (current is TypeDecl typeDecl)
            {
                parts.Add(GenericTypeEmitter.GetTypeNameWithGenerics(typeDecl, typeDatabase));
                current = typeDecl.ParentDecl;
            }
            parts.Reverse();
            return string.Concat(parts) + "Extensions";
        }

        /// <summary>
        /// Maps a Swift standard-library protocol to the runtime marker interface the witness-table
        /// lookup is keyed on, or null when the protocol has no such key.
        /// </summary>
        /// <remarks>
        /// Only the stdlib protocols the runtime itself resolves witness tables for are declarable
        /// this way: the marker interfaces are runtime-owned types that always exist, whereas an
        /// arbitrary protocol's C# interface may not be emitted for this module at all — and a
        /// simple enum, being a plain C# enum, never implements one regardless. Hashable is the
        /// conformance <c>SwiftSet</c> and <c>SwiftDictionary</c> keys demand; Comparable is
        /// <c>SwiftClosedRange</c>'s; Equatable rounds out the trio the collection types are
        /// declared against.
        /// </remarks>
        private static string? GetRuntimeMarkerInterface(SwiftTypeName protocol)
        {
            // Always module-qualified: a SwiftTypeName cannot be built without a module, and the
            // parser's printedName fallback roots an unqualified protocol at "Swift." explicitly.
            return protocol.ModuleQualifiedName switch
            {
                "Swift.Hashable" => "global::Swift.ISwiftHashable",
                "Swift.Equatable" => "global::Swift.ISwiftEquatable",
                "Swift.Comparable" => "global::Swift.ISwiftComparable",
                _ => null
            };
        }

        /// <summary>
        /// Emits a simple enum as a C# enum value type, with an optional extensions class
        /// for instance methods and properties.
        /// </summary>
        private void EmitSimpleEnum(CSharpWriter csWriter, SwiftWriter swiftWriter,
            EnumDecl enumDecl, ModuleDecl moduleDecl, ITypeDatabase typeDatabase, Conductor conductor, TypeHandlerContext context)
        {
            // Simple enums emit as C# enum value types (cases become enum members, not properties),
            // so they bypass ComputePropertyRenames — no CS0542 risk from nested-type collisions.
            // Use GenericTypeEmitter to resolve the name (handles CSharpTypeName renames for nested type collisions)
            var enumName = GenericTypeEmitter.GetTypeNameWithGenerics(enumDecl, typeDatabase);
            var csUnderlyingType = GetCSharpEnumUnderlyingType(enumDecl.RawValueTypeName);

            // Compute case name map for case-insensitive collision avoidance
            var caseNameMap = NameProvider.ComputeCaseNameMap(enumDecl.Cases);

            // Whether the raw-value helpers can ask Swift: a wrapper entry point that runs the enum's own
            // .rawValue / init(rawValue:). Not for a module-internal enum (no wrapper reaches it) or a
            // main-actor one (the wrapper would run its members off the main actor).
            bool rawValueHelpersAskSwift = context.GetEmissionContext() != null
                && !WrapperValidation.IsTypeOrEnclosingModuleInternal(enumDecl)
                && !TypeAnnotationHelper.NeedsMainActorSurfacing(enumDecl, false, false);

            // Emit the C# enum declaration
            XmlDocCommentEmitter.EmitDocComment(csWriter, enumDecl);
            // A case-identity enum that can hold a case the binding does not name (non-frozen, or with
            // an @_spi or unavailable case) says what such a case becomes here (SimpleEnumCrossing).
            bool carriesUnknownCases = SimpleEnumCrossing.GetCaseMap(enumDecl) is not null
                && (!enumDecl.IsFrozen || enumDecl.Cases.Any(c => !c.IsNameable));
            if (carriesUnknownCases && !enumDecl.CrossesAsCaseTag)
            {
                csWriter.WriteLine("/// <remarks>");
                if (enumDecl.HasNameKeyedCaseValues)
                    WriteNameKeyedValueRemarks(csWriter);
                WriteUnknownCaseRemarks(csWriter);
                csWriter.WriteLine("/// </remarks>");
            }
            if (enumDecl.CrossesAsCaseTag)
            {
                // The member values are case identities, not the Swift raw values (EnumDecl.CrossesAsCaseTag):
                // say so where a consumer casting `(long)E.Member` reads it.
                csWriter.WriteLine("/// <remarks>");
                if (enumDecl.HasNameKeyedCaseValues)
                {
                    WriteNameKeyedValueRemarks(csWriter);
                    csWriter.WriteLine("/// They are not the Swift raw values either: a Swift module interface does not publish the raw values");
                    csWriter.WriteLine("/// of a non-<c>@objc</c> enum.");
                }
                else
                {
                    csWriter.WriteLine("/// The member values are the Swift cases' declaration-order indices, not their Swift raw values:");
                    csWriter.WriteLine("/// a Swift module interface does not publish the raw values of a non-<c>@objc</c> enum. Every");
                    csWriter.WriteLine("/// member maps to its own Swift case wherever the binding passes it.");
                }
                if (rawValueHelpersAskSwift)
                {
                    var helperNames = GetRawValueHelperNames(enumDecl);
                    csWriter.WriteLine($"/// Read a case's Swift raw value with <c>{helperNames.To}()</c> and find the case for a raw value");
                    csWriter.WriteLine($"/// with <c>{helperNames.From}</c>; both ask Swift.");
                }
                csWriter.WriteLine("/// Do not cast a member to an integer to get its raw value.");
                if (carriesUnknownCases)
                    WriteUnknownCaseRemarks(csWriter);
                csWriter.WriteLine("/// </remarks>");
            }
            AvailabilityAttributeEmitter.EmitAvailabilityAttributes(csWriter, enumDecl, emitObsolete: true);
            if (SwiftDeclSpelling.HasUnderscoreSwiftName(enumDecl))
                csWriter.WriteLine("[global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]");
            csWriter.WriteLine($"public enum {enumName} : {csUnderlyingType}");
            csWriter.WriteLine("{");
            csWriter.Indent++;

            // Emit enum members (skip @_spi-protected cases and cases unavailable on this platform;
            // each still holds its constant slot)
            foreach (var caseDecl in enumDecl.Cases)
            {
                if (caseDecl.IsUnavailable)
                    RecordUnavailableCaseSkipped(enumDecl, caseDecl, NameProvider.GetCaseName(caseDecl, caseNameMap), BindingItemKind.Property);
                if (!caseDecl.IsNameable)
                    continue;
                var casePascalName = NameProvider.GetCaseName(caseDecl, caseNameMap);

                // The emitted C# member value is the SAME scalar the @_cdecl wrapper marshals
                // this case as (GetCaseMarshalScalar): the real Swift source raw value for
                // integral RawRepresentable enums, a name-keyed identity for a non-frozen
                // case-identity enum, the declaration-order tag otherwise. The
                // two must agree, so both read this one helper. String-raw-value enums keep
                // their tag here and expose the string via ToRawValue/FromRawValue extensions.
                long memberValue = enumDecl.GetCaseMarshalScalar(caseDecl);

                XmlDocCommentEmitter.EmitDocComment(csWriter, caseDecl);
                AvailabilityAttributeEmitter.EmitAvailabilityAttributes(csWriter, caseDecl, parentDecl: enumDecl, emitObsolete: true);
                csWriter.WriteLine($"{casePascalName} = {memberValue},");
            }
            RecordInterfaceOnlyUnavailableCases(enumDecl, simpleEnum: true);

            csWriter.Indent--;
            csWriter.WriteLine("}");
            csWriter.WriteLine();

            // A case floored above the enum is refused before its value reaches Swift, which cannot
            // represent it on an older OS and traps. Every site that hands this enum's value to native
            // code calls the guard the enum's type record names; it is written here, beside the enum.
            // An enum crossing as its raw value also refuses there a value that is the raw value of no
            // case, which the wrapper's init(rawValue:) would find no case for and trap on; Swift
            // answers whether a value names a case through a function written beside the guard.
            if (CaseFloorGuardOf(enumDecl, typeDatabase) != null
                && typeDatabase.TryGetTypeRecord(enumDecl.SwiftTypeName, out var enumRecord))
            {
                RawValueCheck? rawValueCheck = null;
                if (enumRecord.HasCaseFloorGuard && SimpleEnumCaseFloors.RefusesUnnamedRawValues(enumDecl))
                {
                    rawValueCheck = new RawValueCheck(
                        GetCSharpEnumUnderlyingType(enumDecl.RawValueTypeName),
                        typeDatabase.AsyncLibraryName ?? typeDatabase.GetLibraryPath(moduleDecl.Name));
                    EmitNamesRawValueFunction(swiftWriter, enumDecl, rawValueCheck.UnderlyingType);
                }
                SimpleEnumCaseFloors.EmitGuard(csWriter, enumDecl, enumRecord.CSharpTypeName, caseNameMap, rawValueCheck);
            }

            // Emit @_cdecl metadata wrapper for simple enums (needed for correct SwiftOptional<T> layout).
            // Simple enums can't implement ISwiftObject, so metadata is registered via module initializer.
            // Gate on the SAME "can wrapper source spell this type?" predicate the enum-level Swift
            // discard writer consults, not the enum's own flag alone: an enum nested in an internal parent (e.g. one
            // declared in an extension on a foreign receiver that is absent from this module's public
            // set) is unspellable, so its @_cdecl is discarded — recording the C# DllImport+register on
            // the narrower own-flag check leaves a P/Invoke pointing at a symbol nothing defines, which
            // the wrapper-symbol integrity gate rightly fail-closes. The registration is a swallowed
            // no-op when the symbol can't resolve, so skipping both together loses no working capability.
            var metadataEmissionCtx = context.GetEmissionContext();
            if (metadataEmissionCtx != null && !WrapperValidation.IsTypeOrEnclosingModuleInternal(enumDecl))
            {
                var moduleQualified = enumDecl.SwiftTypeName.ModuleQualifiedName;
                var swiftModuleName = enumDecl.SwiftTypeName.Module;
                var metadataSymbol = MetadataWrapperEmitter.GetMetadataSymbolName(swiftModuleName, moduleQualified);
                MetadataWrapperEmitter.EmitIfNeeded(swiftWriter, swiftModuleName, moduleQualified, metadataSymbol, metadataEmissionCtx, enumDecl);

                var wrapperLibName = typeDatabase.AsyncLibraryName ?? typeDatabase.GetLibraryPath(moduleDecl.Name);
                metadataEmissionCtx.RecordSimpleEnumMetadata(enumName, metadataSymbol, wrapperLibName,
                    AvailabilityHelpers.MergeAvailabilityFromAncestors(null, enumDecl));

                // An enum crossing by case identity also gets its case codec, through which the runtime
                // moves it in Swift memory (container elements, slots, Optional payloads, async results).
                var codecMap = SimpleEnumCrossing.GetCaseMap(enumDecl);
                if (SimpleEnumCrossing.HasCaseCodec(codecMap)
                    && metadataEmissionCtx.TryAddMetadataWrapperSymbol(SimpleEnumCrossing.CaseCodecSymbols(metadataSymbol).Load, DeclIdFactory.ForType(enumDecl)))
                {
                    SimpleEnumCrossing.EmitCaseCodec(swiftWriter, codecMap!, moduleQualified, metadataSymbol);
                    metadataEmissionCtx.RecordSimpleEnumCaseCodec(enumName, metadataSymbol, wrapperLibName);
                }

                // Declare the enum's protocol-conformance descriptors alongside its metadata. Both
                // halves are needed to resolve a witness table, and a C# enum can supply neither
                // through the ISwiftObject lane the other type shapes use — so a Set<Enum> or an
                // [Enum: V] parameter would otherwise throw on its first call site even though the
                // Swift conformance is synthesized, exported, and perfectly usable. The descriptor
                // symbol lives in the module's OWN library, not the @_cdecl wrapper library that
                // carries the metadata accessor.
                var conformanceLibName = typeDatabase.GetLibraryPath(moduleDecl.Name);
                foreach (var conformance in enumDecl.Conformances)
                {
                    var markerInterface = GetRuntimeMarkerInterface(conformance.Protocol);
                    if (markerInterface == null)
                        continue;
                    metadataEmissionCtx.RecordSimpleEnumConformance(
                        enumName, markerInterface, conformance.ProtocolConformanceDescriptor, conformanceLibName);
                }
            }

            // Determine if this enum is nested inside another type (not just a module).
            // C# extension methods must be in top-level static classes, so nested enums
            // need their extension classes deferred to namespace level.
            bool isNestedEnum = enumDecl.ParentDecl is TypeDecl;
            string qualifiedEnumName = isNestedEnum ? GetQualifiedEnumName(enumDecl, typeDatabase) : enumName;

            // For a String-raw-value enum, ToRawValue/FromRawValue ask Swift: its interface prints no raw
            // values (`case get = "GET"` prints as `case get`), so the case name is only a guess.
            if (enumDecl.IsStringRawValue && rawValueHelpersAskSwift)
            {
                var wrapperLibName = typeDatabase.AsyncLibraryName ?? typeDatabase.GetLibraryPath(moduleDecl.Name);
                if (isNestedEnum)
                {
                    var flatClassName = GetFlattenedExtensionClassName(enumDecl, typeDatabase);
                    var deferredSw = new System.IO.StringWriter();
                    var deferredWriter = new CSharpWriter(deferredSw);
                    deferredWriter.Indent = 1; // namespace level
                    EmitSwiftBackedStringRawValueExtensions(deferredWriter, swiftWriter, enumDecl, qualifiedEnumName,
                        wrapperLibName, typeDatabase, context.GetEmissionContext(), extensionsClassName: flatClassName);
                    context.GetEmissionContext().AddDeferredEnumExtensionClass(deferredSw.ToString());
                }
                else
                {
                    EmitSwiftBackedStringRawValueExtensions(csWriter, swiftWriter, enumDecl, enumName, wrapperLibName, typeDatabase,
                        context.GetEmissionContext());
                }
            }
            else if (enumDecl.IsStringRawValue)
            {
                if (isNestedEnum)
                {
                    var flatClassName = GetFlattenedExtensionClassName(enumDecl, typeDatabase);
                    var deferredSw = new System.IO.StringWriter();
                    var deferredWriter = new CSharpWriter(deferredSw);
                    deferredWriter.Indent = 1; // namespace level
                    EmitStringRawValueExtensions(deferredWriter, enumDecl, qualifiedEnumName, caseNameMap, extensionsClassName: flatClassName);
                    context.GetEmissionContext().AddDeferredEnumExtensionClass(deferredSw.ToString());
                }
                else
                {
                    EmitStringRawValueExtensions(csWriter, enumDecl, enumName, caseNameMap);
                }
            }

            // For an integral enum whose values cross as case tags, the raw value is Swift's to report:
            // ToRawValue/FromRawValue call its own .rawValue and init(rawValue:).
            if (enumDecl.CrossesAsCaseTag && rawValueHelpersAskSwift)
            {
                var wrapperLibName = typeDatabase.AsyncLibraryName ?? typeDatabase.GetLibraryPath(moduleDecl.Name);
                if (isNestedEnum)
                {
                    var flatClassName = GetFlattenedExtensionClassName(enumDecl, typeDatabase);
                    var deferredSw = new System.IO.StringWriter();
                    var deferredWriter = new CSharpWriter(deferredSw);
                    deferredWriter.Indent = 1; // namespace level
                    EmitIntegralRawValueExtensions(deferredWriter, swiftWriter, enumDecl, qualifiedEnumName,
                        wrapperLibName, typeDatabase, context.GetEmissionContext(), extensionsClassName: flatClassName);
                    context.GetEmissionContext().AddDeferredEnumExtensionClass(deferredSw.ToString());
                }
                else
                {
                    EmitIntegralRawValueExtensions(csWriter, swiftWriter, enumDecl, enumName, wrapperLibName, typeDatabase,
                        context.GetEmissionContext());
                }
            }

            // Emit extension methods class if there are instance methods or properties.
            // Module-internal methods are excluded — they cannot be called from Swift wrappers.
            // Synthesized protocol conformance members are excluded — C# enums handle them natively.
            var instanceMethods = enumDecl.Methods
                .Where(m => !m.IsConstructor && m.MethodType != MethodType.Static && !m.IsModuleInternal)
                .Where(m => !IsSynthesizedMethod(m, enumDecl))
                .ToList();
            var staticMethods = enumDecl.Methods.Where(m => !m.IsConstructor && m.MethodType == MethodType.Static && !m.IsModuleInternal).ToList();
            var instanceProperties = enumDecl.Properties
                .Where(p => !p.IsStatic)
                .Where(p => !IsSynthesizedProperty(p, enumDecl))
                .Where(p => !p.IsModuleInternal)
                .ToList();
            var staticProperties = enumDecl.Properties
                .Where(p => p.IsStatic)
                .Where(p => !IsSynthesizedProperty(p, enumDecl))
                .Where(p => !p.IsModuleInternal)
                .ToList();

            // Record enum operators — equality is handled by C# enum semantics
            foreach (var operatorDecl in enumDecl.Operators)
            {
                if (operatorDecl.Name == "==" || operatorDecl.Name == "!=")
                    ReportCollector.RecordMemberEmitted(operatorDecl);
                else
                    ReportCollector.RecordMemberSkipped(operatorDecl, SkipReason.UnsupportedType, $"Operator '{operatorDecl.Name}' is not supported on simple enum types.");
            }

            // A C# enum declares no indexer and its extensions class can carry none, so a subscript
            // has no C# form here. It is reported, not left out unrecorded.
            foreach (var subscriptDecl in enumDecl.Subscripts)
            {
                ReportCollector.RecordMemberSkipped(subscriptDecl, SkipReason.UnsupportedSignature,
                    "A subscript of an enum projected as a C# enum has no C# form: a C# enum declares no indexer.");
            }

            // The enum's own initializers: the RawRepresentable one is stood in for by the C# enum's
            // raw-value conversion where one is emitted (a cast for an @objc enum, whose value is its raw
            // value; the FromRawValue helper above otherwise).
            var rawValueConversionEmitted = enumDecl.IsStringRawValue
                || (enumDecl.IsIntegralRawRepresentable && (enumDecl.IsObjC || rawValueHelpersAskSwift));
            // Its other initializers become static factories on the extension class where they can.
            var initializerFactories = EmitSimpleEnumInitializers(csWriter, swiftWriter, enumDecl, enumName, isNestedEnum,
                moduleDecl, typeDatabase, context, FindRawValueInitializer(enumDecl), rawValueHelpersAskSwift);
            RecordEnumInitializers(csWriter, enumDecl,
                rawValueConversionEmitted
                    ? RawValueInitializerFate.Bound(GetRawValueHelperNames(enumDecl).From)
                    : WrapperValidation.IsTypeOrEnclosingModuleInternal(enumDecl)
                        ? RawValueInitializerFate.Withheld(SkipReason.ModuleInternal,
                            "the enum's raw value is Swift's to report, and no wrapper entry point reaches a module-internal enum to ask it.",
                            marked: false)
                        : RawValueInitializerFate.Withheld(SkipReason.MissingHandler,
                            "the enum's raw value is Swift's to report, and a main-actor enum gets no raw-value helpers (their wrapper would run the enum's members off the main actor).",
                            marked: false),
                simpleEnum: true, initializerFactories,
                noFactoryReason: !rawValueHelpersAskSwift
                    ? WrapperValidation.IsTypeOrEnclosingModuleInternal(enumDecl)
                        ? "no wrapper entry point reaches a module-internal enum to call its initializer."
                        : "a main-actor enum gets no initializer factories (their wrapper would run the initializer off the main actor)."
                    : !WrapperValidation.IsXCFrameworkMode(typeDatabase)
                        ? "its extension-class factories call a wrapper library, which this run does not build."
                        : null);

            // Record synthesized protocol conformance members — C# enums handle
            // Hashable (GetHashCode), RawRepresentable (underlying value), CaseIterable
            // (Enum.GetValues), etc. natively. These are not "skipped" — their functionality
            // is available via synthesized .NET equivalents.
            foreach (var prop in enumDecl.Properties.Where(p => !p.IsStatic && IsSynthesizedProperty(p, enumDecl)))
                ReportCollector.RecordMemberSynthesized(prop);
            foreach (var method in enumDecl.Methods.Where(m => !m.IsConstructor && m.MethodType != MethodType.Static && IsSynthesizedMethod(m, enumDecl)))
                ReportCollector.RecordMemberSynthesized(method);

            // Check CaseIterable conformance for AllCases property
            var hasCaseIterable = enumDecl.Conformances.Any(c => c.Protocol.Name == "CaseIterable");

            if (instanceMethods.Count > 0 || staticMethods.Count > 0 || instanceProperties.Count > 0
                || staticProperties.Count > 0 || hasCaseIterable)
            {
                if (isNestedEnum)
                {
                    // Buffer extensions at namespace level and defer.
                    // Use the flattened name for the class (ImageProcessingOptionsUnitExtensions)
                    // and the qualified name for type references (ImageProcessingOptions.Unit).
                    var flatClassName = GetFlattenedExtensionClassName(enumDecl, typeDatabase);
                    var deferredSw = new System.IO.StringWriter();
                    var deferredWriter = new CSharpWriter(deferredSw);
                    deferredWriter.Indent = 1; // namespace level
                    EmitSimpleEnumExtensions(deferredWriter, swiftWriter, enumDecl, qualifiedEnumName, instanceMethods,
                        staticMethods, instanceProperties, staticProperties, hasCaseIterable, moduleDecl, typeDatabase, conductor, context,
                        extensionsClassName: flatClassName);
                    var content = deferredSw.ToString();
                    if (!string.IsNullOrWhiteSpace(content))
                        context.GetEmissionContext().AddDeferredEnumExtensionClass(content);
                }
                else
                {
                    EmitSimpleEnumExtensions(csWriter, swiftWriter, enumDecl, enumName, instanceMethods,
                        staticMethods, instanceProperties, staticProperties, hasCaseIterable, moduleDecl, typeDatabase, conductor, context);
                }
            }

            // Emit nested types using base handler
            var emissionCtx = context.GetEmissionContext();
            emissionCtx?.PushTypeNesting(enumName);
            base.HandleBaseDecl(csWriter, swiftWriter, enumDecl.Types, conductor, typeDatabase, context);
            emissionCtx?.PopTypeNesting();
        }

        /// <summary>
        /// Emits the extensions class containing methods and properties for a simple enum.
        /// Instance methods become static extension methods, static methods stay static.
        /// </summary>
        private void EmitSimpleEnumExtensions(CSharpWriter csWriter, SwiftWriter swiftWriter,
            EnumDecl enumDecl, string enumName, List<MethodDecl> instanceMethods, List<MethodDecl> staticMethods,
            List<PropertyDecl> instanceProperties, List<PropertyDecl> staticProperties,
            bool hasCaseIterable, ModuleDecl moduleDecl,
            ITypeDatabase typeDatabase, Conductor conductor, TypeHandlerContext context,
            string? extensionsClassName = null)
        {
            var csUnderlyingType = GetCSharpEnumUnderlyingType(enumDecl.RawValueTypeName);
            var swiftScalarType = GetSwiftScalarType(csUnderlyingType);
            _wrapperLibName = typeDatabase.AsyncLibraryName ?? typeDatabase.GetLibraryPath(moduleDecl.Name);
            _simpleEnumEmissionContext = context.GetEmissionContext();
            _simpleEnumExtensionsClassName = extensionsClassName ?? $"{enumName}Extensions";

            // Buffer extensions content — only emit class if at least one member was emitted
            var bufferSw = new System.IO.StringWriter();
            var bufferWriter = new CSharpWriter(bufferSw);
            bufferWriter.Indent = csWriter.Indent + 1;

            // Pre-emit Utf8Slice struct and Free function at top level if any member returns String or String?
            var hasStringReturn = instanceProperties.Any(p => IsStringOrOptionalStringReturn(p.SwiftTypeSpec))
                || staticProperties.Any(p => IsStringOrOptionalStringReturn(p.SwiftTypeSpec))
                || instanceMethods.Any(m => IsStringOrOptionalStringReturn(m.CSSignature.FirstOrDefault()?.SwiftTypeSpec))
                || staticMethods.Any(m => IsStringOrOptionalStringReturn(m.CSSignature.FirstOrDefault()?.SwiftTypeSpec));
            if (hasStringReturn)
            {
                var emissionCtx = context.GetEmissionContext();
                Utf8SliceEmitter.EmitIfNeeded(swiftWriter, emissionCtx);
                Utf8SliceEmitter.EmitFreeIfNeeded(swiftWriter, moduleDecl.Name, emissionCtx);
            }

            // Emit instance methods as extension methods with Swift wrapper
            foreach (var methodDecl in instanceMethods)
            {
                // Attribute everything this method iteration writes to the MethodDecl.
                // `using` declarations so every early-return path closes the scope without re-indent.
                var methodOwner = FragmentOwners.ForDecl(methodDecl);
                using var methodCsScope = bufferWriter.BeginFragment(methodOwner);
                using var methodSwiftScope = swiftWriter.BeginFragment(methodOwner);
                // Contain one simple-enum extension method. Escalates to the enum type if
                // denying the method alone still faults.
                EmissionSeam.Guard(
                    methodDecl,
                    RecoveryScope.LeafApi,
                    enumDecl,
                    () => EmitSimpleEnumExtensionMethod(bufferWriter, swiftWriter, enumDecl, enumName, methodDecl,
                        moduleDecl, typeDatabase, csUnderlyingType, swiftScalarType));
            }

            // Emit instance properties as extension methods
            foreach (var propertyDecl in instanceProperties)
            {
                // Attribute everything this property iteration writes to the PropertyDecl.
                // `using` declarations so every early-return path closes the scope without re-indent.
                var propOwner = FragmentOwners.ForDecl(propertyDecl);
                using var propCsScope = bufferWriter.BeginFragment(propOwner);
                using var propSwiftScope = swiftWriter.BeginFragment(propOwner);
                // Contain one simple-enum extension property. Escalates to the enum when the
                // leaf denial does not clear a recurring fault.
                EmissionSeam.Guard(
                    propertyDecl,
                    RecoveryScope.LeafApi,
                    enumDecl,
                    () => EmitSimpleEnumExtensionProperty(bufferWriter, swiftWriter, enumDecl, enumName, propertyDecl,
                        moduleDecl, typeDatabase, csUnderlyingType, swiftScalarType));
            }

            // An async static (isolated to a global actor, or declared async) binds through the async
            // bridge every other type's statics take; see EmitSimpleEnumAsyncStatics.
            var asyncStatics = AsyncStaticsOf(enumDecl, staticMethods, staticProperties);

            // Emit static methods directly
            foreach (var methodDecl in staticMethods.Where(m => !asyncStatics.Contains(m)))
            {
                // Attribute everything this method iteration writes to the MethodDecl.
                // `using` declarations so every early-return path closes the scope without re-indent.
                var staticMethodOwner = FragmentOwners.ForDecl(methodDecl);
                using var staticMethodCsScope = bufferWriter.BeginFragment(staticMethodOwner);
                using var staticMethodSwiftScope = swiftWriter.BeginFragment(staticMethodOwner);
                // Contain one simple-enum static method. Escalates to the enclosing enum rather
                // than the module if the fault sticks after leaf denial.
                EmissionSeam.Guard(
                    methodDecl,
                    RecoveryScope.LeafApi,
                    enumDecl,
                    () => EmitSimpleEnumStaticMethod(bufferWriter, swiftWriter, enumDecl, enumName, methodDecl,
                        moduleDecl, typeDatabase, csUnderlyingType, swiftScalarType));
            }

            // Emit static properties
            foreach (var propertyDecl in staticProperties.Where(p => !asyncStatics.Contains(p)))
            {
                // Attribute everything this property iteration writes to the PropertyDecl.
                // `using` declarations so every early-return path closes the scope without re-indent.
                var staticPropOwner = FragmentOwners.ForDecl(propertyDecl);
                using var staticPropCsScope = bufferWriter.BeginFragment(staticPropOwner);
                using var staticPropSwiftScope = swiftWriter.BeginFragment(staticPropOwner);
                // Contain one simple-enum static property. Escalates to the enum type on a
                // sticky fault in shared static-enum surface.
                EmissionSeam.Guard(
                    propertyDecl,
                    RecoveryScope.LeafApi,
                    enumDecl,
                    () => EmitSimpleEnumStaticProperty(bufferWriter, swiftWriter, enumDecl, enumName, propertyDecl,
                        moduleDecl, typeDatabase, csUnderlyingType, swiftScalarType));
            }

            EmitSimpleEnumAsyncStatics(bufferWriter, swiftWriter, enumDecl, asyncStatics, instanceProperties, staticProperties,
                typeDatabase, conductor, context);

            // Emit CaseIterable AllCases property (pure C#, no Swift P/Invoke)
            if (hasCaseIterable)
            {
                EmitCaseIterableAllCases(bufferWriter, enumDecl, enumName);
            }

            var bufferedContent = bufferSw.ToString();
            if (!string.IsNullOrWhiteSpace(bufferedContent))
            {
                var className = extensionsClassName ?? $"{enumName}Extensions";
                csWriter.WriteLine($"public static partial class {className}");
                csWriter.WriteLine("{");
                // Carry across the boundaries bufferWriter recorded, so each extension member keeps
                // its own provenance instead of collapsing onto the generated extensions class.
                csWriter.WriteAbsorbing(bufferedContent, bufferWriter);
                csWriter.WriteLine("}");
                csWriter.WriteLine();
            }
        }

        /// <summary>
        /// Emits pure C# ToRawValue/FromRawValue extension methods for a String-raw-value enum whose helpers
        /// cannot ask Swift (module-internal or main-actor). Uses raw values from the interface when it prints
        /// them and otherwise the case names, which are Swift's raw values only for a case declared without one.
        /// </summary>
        private static void EmitStringRawValueExtensions(CSharpWriter csWriter, EnumDecl enumDecl, string enumName, EnumCaseNameMap? caseNameMap = null, string? extensionsClassName = null)
        {
            var className = extensionsClassName ?? $"{enumName}Extensions";
            csWriter.WriteLine($"public static partial class {className}");
            csWriter.WriteLine("{");
            csWriter.Indent++;

            // The extensions class carries none of the enum's attributes, so each helper advertises the
            // enum's floor (declared or inferred), which its signature names. The arms map constants
            // and reach no native code; a case floored above the enum is named under a CA1416
            // suppression, since naming it there runs nothing the OS may lack.
            var casesFlooredAboveEnum = enumDecl.Cases.Any(c => c.IsNameable && c.AvailabilityAnnotations is { Count: > 0 });

            // ToRawValue()
            EmitEnumFloorAttributes(csWriter, enumDecl);
            var helperNames = GetRawValueHelperNames(enumDecl);
            csWriter.WriteLine($"public static string {helperNames.To}(this {enumName} value)");
            csWriter.WriteLine("{");
            csWriter.Indent++;
            if (casesFlooredAboveEnum)
                csWriter.WriteLine("#pragma warning disable CA1416");
            csWriter.WriteLine("return value switch");
            csWriter.WriteLine("{");
            csWriter.Indent++;
            foreach (var caseDecl in enumDecl.Cases)
            {
                if (!caseDecl.IsNameable) continue;
                var casePascalName = NameProvider.GetCaseName(caseDecl, caseNameMap);
                var rawValue = caseDecl.RawValue ?? caseDecl.Name;
                csWriter.WriteLine($"{enumName}.{casePascalName} => \"{rawValue}\",");
            }
            csWriter.WriteLine($"_ => throw new ArgumentOutOfRangeException(nameof(value), value, null),");
            csWriter.Indent--;
            csWriter.WriteLine("};");
            if (casesFlooredAboveEnum)
                csWriter.WriteLine("#pragma warning restore CA1416");
            csWriter.Indent--;
            csWriter.WriteLine("}");
            csWriter.WriteLine();

            // FromRawValue()
            EmitEnumFloorAttributes(csWriter, enumDecl);
            csWriter.WriteLine($"public static {enumName}? {helperNames.From}(string rawValue)");
            csWriter.WriteLine("{");
            csWriter.Indent++;
            if (casesFlooredAboveEnum)
                csWriter.WriteLine("#pragma warning disable CA1416");
            csWriter.WriteLine("return rawValue switch");
            csWriter.WriteLine("{");
            csWriter.Indent++;
            foreach (var caseDecl in enumDecl.Cases)
            {
                if (!caseDecl.IsNameable) continue;
                var casePascalName = NameProvider.GetCaseName(caseDecl, caseNameMap);
                var rawValue = caseDecl.RawValue ?? caseDecl.Name;
                csWriter.WriteLine($"\"{rawValue}\" => {enumName}.{casePascalName},");
            }
            csWriter.WriteLine("_ => null,");
            csWriter.Indent--;
            csWriter.WriteLine("};");
            if (casesFlooredAboveEnum)
                csWriter.WriteLine("#pragma warning restore CA1416");
            csWriter.Indent--;
            csWriter.WriteLine("}");

            csWriter.Indent--;
            csWriter.WriteLine("}");
            csWriter.WriteLine();
        }

        /// <summary>
        /// Emits <c>ToRawValue</c>/<c>FromRawValue</c> for a String-backed simple enum by asking Swift. A
        /// module interface prints no raw values for a non-<c>@objc</c> enum (<c>case get = "GET"</c> prints
        /// as <c>case get</c>), so the binding cannot spell them itself: a wrapper maps the case tag to the
        /// case and copies its <c>.rawValue</c>'s UTF-8 into a caller buffer (returning the length, so a
        /// longer value is fetched again into a buffer that fits), and another decodes the UTF-8 it is
        /// handed and runs <c>init(rawValue:)</c>, returning the case's tag or reporting that none matched.
        /// </summary>
        private void EmitSwiftBackedStringRawValueExtensions(CSharpWriter csWriter, SwiftWriter swiftWriter,
            EnumDecl enumDecl, string enumName, string wrapperLibName, ITypeDatabase typeDatabase,
            ModuleEmissionContext? emissionContext, string? extensionsClassName = null)
        {
            var csUnderlyingType = GetCSharpEnumUnderlyingType(enumDecl.RawValueTypeName);
            var swiftScalarType = GetSwiftScalarType(csUnderlyingType);
            var enumQualifiedName = enumDecl.SwiftTypeName.ModuleQualifiedName;
            var sanitizedName = enumQualifiedName.Replace(".", "_");
            var toRawSymbol = $"SBW_{sanitizedName}_ToRawValue";
            var fromRawSymbol = $"SBW_{sanitizedName}_FromRawValue";
            var identifierPath = GetSwiftWrapperIdentifierPath(enumDecl);
            var availability = WrapperEmitterHelpers.MergeAvailability(null, enumDecl);

            swiftWriter.WriteLine($"// UTF-8 raw value of a {enumQualifiedName} case, for ToRawValue: copied when it fits, length returned.");
            WrapperEmitterHelpers.EmitSwiftAvailability(swiftWriter, availability);
            swiftWriter.WriteLine($"@_cdecl(\"{toRawSymbol}\")");
            swiftWriter.WriteLine($"public func _sbw_{identifierPath}_toRawValue(_ tag: {swiftScalarType}, _ buffer: Swift.UnsafeMutableRawPointer?, _ capacity: Swift.Int) -> Swift.Int {{");
            swiftWriter.Indent++;
            // A value that names no case reports length -1, refused on the managed side.
            EmitTagToEnumSwitch(swiftWriter, enumDecl, enumQualifiedName, swiftScalarType, noCaseStatement: "return -1");
            swiftWriter.WriteLine($"var rawValue: Swift.String = {SwiftCaseLocal}.rawValue");
            swiftWriter.WriteLine("return rawValue.withUTF8 { utf8 in");
            swiftWriter.Indent++;
            swiftWriter.WriteLine("if let buffer = buffer, let base = utf8.baseAddress, utf8.count <= capacity {");
            swiftWriter.WriteLine("    buffer.copyMemory(from: Swift.UnsafeRawPointer(base), byteCount: utf8.count)");
            swiftWriter.WriteLine("}");
            swiftWriter.WriteLine("return utf8.count");
            swiftWriter.Indent--;
            swiftWriter.WriteLine("}");
            swiftWriter.Indent--;
            swiftWriter.WriteLine("}");
            swiftWriter.WriteLine();

            swiftWriter.WriteLine($"// Case of a {enumQualifiedName} UTF-8 raw value, for FromRawValue.");
            WrapperEmitterHelpers.EmitSwiftAvailability(swiftWriter, availability);
            swiftWriter.WriteLine($"@_cdecl(\"{fromRawSymbol}\")");
            swiftWriter.WriteLine($"public func _sbw_{identifierPath}_fromRawValue(_ bytes: Swift.UnsafePointer<Swift.UInt8>?, _ count: Swift.Int, _ found: Swift.UnsafeMutablePointer<Swift.UInt8>) -> {swiftScalarType} {{");
            swiftWriter.Indent++;
            swiftWriter.WriteLine("let rawValue = Swift.String(decoding: Swift.UnsafeBufferPointer(start: count > 0 ? bytes : nil, count: count > 0 ? count : 0), as: Swift.UTF8.self)");
            swiftWriter.WriteLine($"guard let result = {enumQualifiedName}(rawValue: rawValue) else {{ found.pointee = 0; return 0 }}");
            swiftWriter.WriteLine("found.pointee = 1");
            EmitEnumToTagSwitch(swiftWriter, enumDecl, enumQualifiedName, "result", swiftScalarType,
                unnamedCaseStatement: FromRawValueUnnamedCase);
            swiftWriter.Indent--;
            swiftWriter.WriteLine("}");
            swiftWriter.WriteLine();

            var className = extensionsClassName ?? $"{enumName}Extensions";
            var caseFloorGuard = CaseFloorGuardOf(enumDecl, typeDatabase);
            csWriter.WriteLine($"public static partial class {className}");
            csWriter.WriteLine("{");
            csWriter.Indent++;

            csWriter.WriteLine("/// <summary>The Swift raw value of this case, read from Swift's <c>rawValue</c>.</summary>");
            EmitEnumFloorAttributes(csWriter, enumDecl);
            var helperNames = GetRawValueHelperNames(enumDecl);
            csWriter.WriteLine($"public static unsafe string {helperNames.To}(this {enumName} value)");
            csWriter.WriteLine("{");
            csWriter.Indent++;
            csWriter.WriteLine($"var tag = {SimpleEnumCaseFloors.ToNative(caseFloorGuard, csUnderlyingType, "value")};");
            csWriter.WriteLine("const int StackCapacity = 128;");
            csWriter.WriteLine("byte* stackBuffer = stackalloc byte[StackCapacity];");
            csWriter.WriteLine("var length = PInvoke_ToRawValue(tag, stackBuffer, StackCapacity);");
            // Swift maps the value to its case (a published member, or a case the binding does not
            // name that Swift handed out) and reports -1 for any other value.
            csWriter.WriteLine("if (length < 0)");
            csWriter.WriteLine("    throw new global::System.ArgumentOutOfRangeException(nameof(value), value, null);");
            csWriter.WriteLine("if (length <= StackCapacity)");
            csWriter.WriteLine("    return global::System.Text.Encoding.UTF8.GetString(stackBuffer, (int)length);");
            csWriter.WriteLine("var heapBuffer = new byte[length];");
            csWriter.WriteLine("fixed (byte* heap = heapBuffer)");
            csWriter.WriteLine("    PInvoke_ToRawValue(tag, heap, length);");
            csWriter.WriteLine("return global::System.Text.Encoding.UTF8.GetString(heapBuffer);");
            csWriter.Indent--;
            csWriter.WriteLine("}");
            csWriter.WriteLine();

            csWriter.WriteLine("/// <summary>");
            csWriter.WriteLine("/// The case whose Swift raw value is <paramref name=\"rawValue\"/>, found by Swift's");
            csWriter.WriteLine("/// <c>init(rawValue:)</c>, or null when no case has that raw value (or it is null).");
            csWriter.WriteLine("/// </summary>");
            EmitEnumFloorAttributes(csWriter, enumDecl);
            csWriter.WriteLine($"public static unsafe {enumName}? {helperNames.From}(string rawValue)");
            csWriter.WriteLine("{");
            csWriter.Indent++;
            csWriter.WriteLine("if (rawValue is null)");
            csWriter.WriteLine("    return null;");
            csWriter.WriteLine("var utf8 = global::System.Text.Encoding.UTF8.GetBytes(rawValue);");
            csWriter.WriteLine("byte found = 0;");
            csWriter.WriteLine($"{csUnderlyingType} tag;");
            csWriter.WriteLine("fixed (byte* bytes = utf8)");
            csWriter.WriteLine("    tag = PInvoke_FromRawValue(bytes, utf8.Length, &found);");
            csWriter.WriteLine($"return found != 0 ? ({enumName})tag : null;");
            csWriter.Indent--;
            csWriter.WriteLine("}");
            csWriter.WriteLine();

            csWriter.WriteLine($"[global::System.Runtime.InteropServices.LibraryImport(\"{wrapperLibName}\", EntryPoint = \"{toRawSymbol}\")]");
            csWriter.WriteLine($"private static unsafe partial nint PInvoke_ToRawValue({csUnderlyingType} tag, byte* buffer, nint capacity);");
            csWriter.WriteLine();
            csWriter.WriteLine($"[global::System.Runtime.InteropServices.LibraryImport(\"{wrapperLibName}\", EntryPoint = \"{fromRawSymbol}\")]");
            csWriter.WriteLine($"private static unsafe partial {csUnderlyingType} PInvoke_FromRawValue(byte* bytes, nint count, byte* found);");
            RecordRawValueHelpers(emissionContext, className, enumName, helperNames, "string", toRawSymbol, fromRawSymbol);

            csWriter.Indent--;
            csWriter.WriteLine("}");
            csWriter.WriteLine();
        }

        /// <summary>
        /// The wrapper function a raw-value enum's <c>Require</c> asks whether a raw value names a case
        /// (<see cref="SimpleEnumCaseFloors.RefusesUnnamedRawValues"/>): 1 when <c>init(rawValue:)</c>
        /// finds one, 0 otherwise, a value outside the raw type's range included.
        /// </summary>
        private static void EmitNamesRawValueFunction(SwiftWriter swiftWriter, EnumDecl enumDecl, string csUnderlyingType)
        {
            var swiftScalarType = GetSwiftScalarType(csUnderlyingType);
            var enumQualifiedName = enumDecl.SwiftTypeName.ModuleQualifiedName;
            swiftWriter.WriteLine($"// Whether a raw value names a case of {enumQualifiedName}, for the guard its C# values pass on their way here.");
            WrapperEmitterHelpers.EmitSwiftAvailability(swiftWriter, WrapperEmitterHelpers.MergeAvailability(null, enumDecl));
            swiftWriter.WriteLine($"@_cdecl(\"{SimpleEnumCaseFloors.NamesRawValueSymbol(enumDecl)}\")");
            swiftWriter.WriteLine($"public func {SimpleEnumCaseFloors.NamesRawValueSwiftFunction(enumDecl)}(_ rawValue: {swiftScalarType}) -> Swift.UInt8 {{");
            swiftWriter.Indent++;
            swiftWriter.WriteLine($"guard let raw = {enumQualifiedName}.RawValue(exactly: rawValue) else {{ return 0 }}");
            swiftWriter.WriteLine($"return {enumQualifiedName}(rawValue: raw) == nil ? 0 : 1");
            swiftWriter.Indent--;
            swiftWriter.WriteLine("}");
            swiftWriter.WriteLine();
        }

        /// <summary>
        /// Emits <c>ToRawValue</c>/<c>FromRawValue</c> for an integral enum whose values cross as case tags
        /// (<see cref="EnumDecl.CrossesAsCaseTag"/>). The binding does not know its raw values, so both ask
        /// Swift: a wrapper maps the case tag to the case and returns its <c>.rawValue</c>, and another runs
        /// <c>init(rawValue:)</c> and returns the case's tag, or reports that no case has that raw value.
        /// </summary>
        private void EmitIntegralRawValueExtensions(CSharpWriter csWriter, SwiftWriter swiftWriter,
            EnumDecl enumDecl, string enumName, string wrapperLibName, ITypeDatabase typeDatabase,
            ModuleEmissionContext? emissionContext, string? extensionsClassName = null)
        {
            var csUnderlyingType = GetCSharpEnumUnderlyingType(enumDecl.RawValueTypeName);
            var swiftScalarType = GetSwiftScalarType(csUnderlyingType);
            var swiftRawType = CdeclParamMapper.GetSwiftRawValueType(enumDecl.RawValueTypeName);
            var enumQualifiedName = enumDecl.SwiftTypeName.ModuleQualifiedName;
            var sanitizedName = enumQualifiedName.Replace(".", "_");
            var toRawSymbol = $"SBW_{sanitizedName}_ToRawValue";
            var fromRawSymbol = $"SBW_{sanitizedName}_FromRawValue";
            var identifierPath = GetSwiftWrapperIdentifierPath(enumDecl);
            var availability = WrapperEmitterHelpers.MergeAvailability(null, enumDecl);

            // Swift: tag -> case -> .rawValue. The tag switch names a floored case only under #available.
            swiftWriter.WriteLine($"// Raw value of a {enumQualifiedName} case, for ToRawValue.");
            WrapperEmitterHelpers.EmitSwiftAvailability(swiftWriter, availability);
            swiftWriter.WriteLine($"@_cdecl(\"{toRawSymbol}\")");
            swiftWriter.WriteLine($"public func _sbw_{identifierPath}_toRawValue(_ tag: {swiftScalarType}, _ found: Swift.UnsafeMutablePointer<Swift.UInt8>) -> {swiftRawType} {{");
            swiftWriter.Indent++;
            // A value that names no case clears the found flag, refused on the managed side.
            EmitTagToEnumSwitch(swiftWriter, enumDecl, enumQualifiedName, swiftScalarType, noCaseStatement: "found.pointee = 0; return 0");
            swiftWriter.WriteLine("found.pointee = 1");
            swiftWriter.WriteLine($"return {SwiftCaseLocal}.rawValue");
            swiftWriter.Indent--;
            swiftWriter.WriteLine("}");
            swiftWriter.WriteLine();

            // Swift: raw value -> init(rawValue:) -> tag, with a found flag.
            swiftWriter.WriteLine($"// Case of a {enumQualifiedName} raw value, for FromRawValue.");
            WrapperEmitterHelpers.EmitSwiftAvailability(swiftWriter, availability);
            swiftWriter.WriteLine($"@_cdecl(\"{fromRawSymbol}\")");
            swiftWriter.WriteLine($"public func _sbw_{identifierPath}_fromRawValue(_ rawValue: {swiftRawType}, _ found: Swift.UnsafeMutablePointer<Swift.UInt8>) -> {swiftScalarType} {{");
            swiftWriter.Indent++;
            swiftWriter.WriteLine($"guard let result = {enumQualifiedName}(rawValue: rawValue) else {{ found.pointee = 0; return 0 }}");
            swiftWriter.WriteLine("found.pointee = 1");
            EmitEnumToTagSwitch(swiftWriter, enumDecl, enumQualifiedName, "result", swiftScalarType,
                unnamedCaseStatement: FromRawValueUnnamedCase);
            swiftWriter.Indent--;
            swiftWriter.WriteLine("}");
            swiftWriter.WriteLine();

            var className = extensionsClassName ?? $"{enumName}Extensions";
            var caseFloorGuard = CaseFloorGuardOf(enumDecl, typeDatabase);
            csWriter.WriteLine($"public static partial class {className}");
            csWriter.WriteLine("{");
            csWriter.Indent++;

            csWriter.WriteLine("/// <summary>");
            csWriter.WriteLine("/// The Swift raw value of this case, read from Swift's <c>rawValue</c>. The member's own integer");
            csWriter.WriteLine("/// value is its case index, not its raw value.");
            csWriter.WriteLine("/// </summary>");
            EmitEnumFloorAttributes(csWriter, enumDecl);
            var helperNames = GetRawValueHelperNames(enumDecl);
            csWriter.WriteLine($"public static unsafe {csUnderlyingType} {helperNames.To}(this {enumName} value)");
            csWriter.WriteLine("{");
            csWriter.Indent++;
            csWriter.WriteLine($"var tag = {SimpleEnumCaseFloors.ToNative(caseFloorGuard, csUnderlyingType, "value")};");
            // Swift maps the value to its case (a published member, or a case the binding does not
            // name that Swift handed out) and clears the flag for any other value.
            csWriter.WriteLine("byte found = 0;");
            csWriter.WriteLine("var rawValue = PInvoke_ToRawValue(tag, &found);");
            csWriter.WriteLine("if (found == 0)");
            csWriter.WriteLine("    throw new global::System.ArgumentOutOfRangeException(nameof(value), value, null);");
            csWriter.WriteLine("return rawValue;");
            csWriter.Indent--;
            csWriter.WriteLine("}");
            csWriter.WriteLine();

            csWriter.WriteLine("/// <summary>");
            csWriter.WriteLine("/// The case whose Swift raw value is <paramref name=\"rawValue\"/>, found by Swift's");
            csWriter.WriteLine("/// <c>init(rawValue:)</c>, or null when no case has that raw value.");
            csWriter.WriteLine("/// </summary>");
            EmitEnumFloorAttributes(csWriter, enumDecl);
            csWriter.WriteLine($"public static unsafe {enumName}? {helperNames.From}({csUnderlyingType} rawValue)");
            csWriter.WriteLine("{");
            csWriter.Indent++;
            csWriter.WriteLine("byte found = 0;");
            csWriter.WriteLine("var tag = PInvoke_FromRawValue(rawValue, &found);");
            csWriter.WriteLine($"return found != 0 ? ({enumName})tag : null;");
            csWriter.Indent--;
            csWriter.WriteLine("}");
            csWriter.WriteLine();

            csWriter.WriteLine($"[global::System.Runtime.InteropServices.LibraryImport(\"{wrapperLibName}\", EntryPoint = \"{toRawSymbol}\")]");
            csWriter.WriteLine($"private static unsafe partial {csUnderlyingType} PInvoke_ToRawValue({csUnderlyingType} tag, byte* found);");
            csWriter.WriteLine();
            csWriter.WriteLine($"[global::System.Runtime.InteropServices.LibraryImport(\"{wrapperLibName}\", EntryPoint = \"{fromRawSymbol}\")]");
            csWriter.WriteLine($"private static unsafe partial {csUnderlyingType} PInvoke_FromRawValue({csUnderlyingType} rawValue, byte* found);");
            RecordRawValueHelpers(emissionContext, className, enumName, helperNames, csUnderlyingType, toRawSymbol, fromRawSymbol);

            csWriter.Indent--;
            csWriter.WriteLine("}");
            csWriter.WriteLine();
        }

        /// <summary>
        /// Lists the raw-value helpers that ask Swift in the API manifest under the wrappers they
        /// call: they are public surface with a native symbol like any extension member, so a later
        /// generator that stops declaring one is a removal the manifest gate sees. They stand for no
        /// single Swift declaration (their names are the runtime's raw-value contract), so they carry
        /// no declaration record.
        /// </summary>
        private static void RecordRawValueHelpers(ModuleEmissionContext? emissionContext, string className,
            string enumName, (string To, string From) helperNames, string rawType, string toRawSymbol, string fromRawSymbol)
        {
            if (emissionContext is null)
                return;
            emissionContext.RecordApiManifestEntry(
                $"{className}.{helperNames.To}{ModuleEmissionContext.FormatParameterPortion([$"this {enumName}"])}", toRawSymbol);
            emissionContext.RecordApiManifestEntry(
                $"{className}.{helperNames.From}{ModuleEmissionContext.FormatParameterPortion([rawType])}", fromRawSymbol);
        }

        /// <summary>
        /// What a <c>FromRawValue</c> wrapper does with a case its tag switch cannot name (an
        /// <c>@_spi</c> case, which has no C# member): report that no member has the raw value.
        /// </summary>
        private const string FromRawValueUnnamedCase = "found.pointee = 0; return 0";

        /// <summary>The remark on an enum whose member values are keyed by case name (<see cref="EnumDecl.HasNameKeyedCaseValues"/>).</summary>
        private static void WriteNameKeyedValueRemarks(CSharpWriter csWriter)
        {
            csWriter.WriteLine("/// <para>Each member value identifies its Swift case by name and is the same in every binding of the");
            csWriter.WriteLine("/// enum, whichever SDK it was generated from; it is not the case's position, and <c>default</c> is no case.");
            csWriter.WriteLine("/// Every member maps to its own Swift case wherever the binding passes it.</para>");
        }

        /// <summary>What a case the binding does not name becomes in C# (see <see cref="SimpleEnumCrossing"/>).</summary>
        private static void WriteUnknownCaseRemarks(CSharpWriter csWriter)
        {
            csWriter.WriteLine("/// <para>A case this binding does not name (one a newer OS release adds, or one the module interface");
            csWriter.WriteLine("/// hides) arrives as an unnamed value: it equals no member, so <c>Enum.IsDefined</c> is false for it,");
            csWriter.WriteLine("/// and it is never reported as a case it is not. Passed back to Swift it is the same case again. The");
            csWriter.WriteLine("/// value is meaningful only in the process that received it; Swift refuses a value that names no case.</para>");
        }

        /// <summary>
        /// The C# names of an enum's raw-value helpers: <c>ToRawValue</c> and <c>FromRawValue</c>, unless
        /// the enum declares a member of its own that projects to the same name into the same
        /// extensions class (a Swift <c>toRawValue()</c> or <c>fromRawValue(_:)</c>), which would not
        /// compile beside it. Then the helper is <c>ToSwiftRawValue</c> / <c>FromSwiftRawValue</c>, and
        /// failing that the name with the enum's own appended (and <c>Case</c> after it until it is
        /// free). Each name is chosen on its own.
        /// </summary>
        internal static (string To, string From) GetRawValueHelperNames(EnumDecl enumDecl)
        {
            var propertyNames = new HashSet<string>(enumDecl.Properties.Select(p => p.Name), StringComparer.Ordinal);
            var taken = new HashSet<string>(StringComparer.Ordinal);
            foreach (var method in enumDecl.Methods)
            {
                taken.Add(NameProvider.ToPascalCase(method.Name));
                taken.Add(NameProvider.GetPublicMethodName(PublicMethodNameContext.ForMethod(method, propertyNames)));
            }
            foreach (var property in enumDecl.Properties)
            {
                var pascal = NameProvider.ToPascalCase(property.Name);
                taken.Add(pascal);
                taken.Add("Get" + pascal);
                taken.Add("Set" + pascal);
            }

            string Pick(string verb)
            {
                foreach (var candidate in new[] { $"{verb}RawValue", $"{verb}SwiftRawValue" })
                {
                    if (!taken.Contains(candidate))
                        return candidate;
                }
                // The enum-suffixed name, lengthened until no member of the enum's own has it.
                var name = $"{verb}SwiftRawValueOf{NameProvider.ToPascalCase(enumDecl.Name)}";
                while (taken.Contains(name))
                    name += "Case";
                return name;
            }
            return (Pick("To"), Pick("From"));
        }

        /// <summary>
        /// The enum's floor (its own merged with its enclosing types', declared or inferred) on a
        /// pure C# helper in the extensions class, which names the enum but carries none of its
        /// attributes; nothing when the enum has no floor.
        /// </summary>
        private static void EmitEnumFloorAttributes(CSharpWriter csWriter, EnumDecl enumDecl) =>
            AvailabilityAttributeEmitter.EmitAvailabilityAttributes(csWriter,
                AvailabilityHelpers.MergeAvailabilityFromAncestors(null, enumDecl), parentDecl: null, emitObsolete: false);

        /// <summary>
        /// Emits a single instance method as a static extension method with Swift wrapper.
        /// </summary>
        private void EmitSimpleEnumExtensionMethod(CSharpWriter csWriter, SwiftWriter swiftWriter,
            EnumDecl enumDecl, string enumName, MethodDecl methodDecl, ModuleDecl moduleDecl,
            ITypeDatabase typeDatabase, string csUnderlyingType, string swiftScalarType)
        {
            var moduleName = moduleDecl.Name;
            var methodPascalName = NameProvider.ToPascalCase(methodDecl.Name);
            // An async instance member binds through the enum-receiver async bridge.
            if (methodDecl.IsAsync)
            {
                EmitSimpleEnumAsyncInstanceMember(csWriter, swiftWriter, enumDecl, enumName, methodDecl, asyncProperty: null,
                    moduleDecl, typeDatabase, csUnderlyingType, swiftScalarType);
                return;
            }
            bool throws = methodDecl.Throws;

            // Determine return type
            var returnTypeSpec = methodDecl.CSSignature.FirstOrDefault()?.SwiftTypeSpec;
            bool returnsEnum = IsSimpleEnumReturn(returnTypeSpec, enumDecl, typeDatabase);
            bool returnsVoid = returnTypeSpec == null || IsVoidReturn(returnTypeSpec);
            bool returnsString = !returnsVoid && IsStringReturn(returnTypeSpec);

            string csReturnType;
            if (returnsVoid)
                csReturnType = "void";
            else if (returnsEnum)
                csReturnType = enumName;
            else if (returnsString)
                csReturnType = "string";
            else
            {
                csReturnType = GetSimpleReturnType(returnTypeSpec!, typeDatabase) ?? null!;
                if (csReturnType == null)
                {
                    ReportCollector.RecordMemberSkipped(methodDecl,
                        SkipReason.UnsupportedSignature, "Return type is unsupported for simple enum extension method.");
                    return;
                }
            }

            // Validate all parameters BEFORE emitting anything
            // Skip parameters at index 0 (return type) and any 'self' parameters
            var paramDecls = methodDecl.CSSignature
                .Skip(1) // skip return type
                .Where(a => a.Name != "self")
                .ToList();

            // A mutating member takes its receiver by reference and leaves in it the case the Swift
            // member left, as Swift's own `value.toggle()` does to a variable.
            bool mutating = methodDecl.IsMutating;
            var csParams = new List<string> { mutating ? $"this ref {enumName} self" : $"this {enumName} self" };
            var csParamNames = new List<string> { "self" };
            foreach (var param in paramDecls)
            {
                bool isEnumParam = IsSimpleEnumParam(param.SwiftTypeSpec, enumDecl);
                var paramType = isEnumParam ? enumName : GetSimpleParamType(param.SwiftTypeSpec, typeDatabase);
                if (paramType == null)
                {
                    ReportCollector.RecordMemberSkipped(methodDecl,
                        SkipReason.UnsupportedSignature, $"Parameter '{param.Name}' has unsupported type for simple enum extension method.");
                    return;
                }
                var csParamName = NameProvider.GetCSharpParameterName(param);
                csParamNames.Add(csParamName);
                csParams.Add($"{paramType} {csParamName}");
            }

            // The string-return body's scratch locals share a scope with those parameters, so they
            // are minted against them: a parameter spelled like one keeps its name, the local moves.
            var bodyScope = new SyntheticNameScope(csParamNames);
            var memberArgs = PlanMemberArguments(paramDecls, enumDecl, typeDatabase, csUnderlyingType, bodyScope);
            var errorChannel = PlanErrorChannel(throws, moduleName, bodyScope);
            var selfOut = mutating ? bodyScope.Mint("selfOut") : null;

            // All parameters validated — now emit Swift wrapper
            var wrapperSymbol = $"SBW_{moduleName}_{enumName}_{methodDecl.Name}_{DeterministicHash8(methodDecl.MangledName)}";
            // simple-enum instance method wrapper. The
            // _simpleEnumEmissionContext is a per-enum context disjoint from regular
            // type emission; wrapper symbols include the enum name, so cross-emitter
            // collision is impossible. Per-kind method bucket is collision-safe.
            _simpleEnumEmissionContext?.TryAddMethodWrapperSymbol(wrapperSymbol, DeclIdFactory.ForMethod(methodDecl));
            EmitSimpleEnumSwiftWrapper(swiftWriter, enumDecl, methodDecl, wrapperSymbol,
                swiftScalarType, moduleName, returnsEnum, returnsString);
            // The Swift wrapper above is written @MainActor off the same decision.
            var mainActor = TypeAnnotationHelper.NeedsMainActorSurfacing(
                enumDecl, methodDecl.IsMainActorIsolated, methodDecl.IsNonisolated);

            if (returnsString)
            {
                // String return: use Utf8Slice marshalling pattern
                // Utf8Slice struct is shared at module level

                TypeAnnotationHelper.EmitMainActorMemberHeader(csWriter, mainActor);
                EmitMemberAvailabilityAttributes(csWriter, methodDecl, enumDecl);
                csWriter.WriteLine($"public static unsafe string {methodPascalName}({string.Join(", ", csParams)})");
                csWriter.WriteLine("{");
                csWriter.Indent++;
                TypeAnnotationHelper.EmitMainActorGuard(csWriter, mainActor);
                EmitMemberAvailabilityGuard(csWriter, methodDecl, enumDecl, $"{enumName}.{methodPascalName}");
                var callArgs = new List<string> { SimpleEnumCaseFloors.ToNative(CaseFloorGuardOf(enumDecl, typeDatabase), csUnderlyingType, "self") };
                if (selfOut is not null)
                    callArgs.Add($"out {selfOut}");
                callArgs.AddRange(memberArgs.CallArgs);
                if (errorChannel is not null)
                    callArgs.Add(errorChannel.CallArgument);
                var resultPtrName = bodyScope.Mint("resultPtr");
                var sliceName = bodyScope.Mint("slice");
                csWriter.WriteLine($"IntPtr {resultPtrName};");
                if (selfOut is not null)
                    csWriter.WriteLine($"{csUnderlyingType} {selfOut};");
                errorChannel?.WriteDeclaration(csWriter);
                WritePinnedNativeCall(csWriter, memberArgs,
                    () => csWriter.WriteLine($"{resultPtrName} = PInvoke_{methodPascalName}({string.Join(", ", callArgs)});"));
                // Before a thrown error is raised: Swift keeps a mutation made before the throw.
                if (selfOut is not null)
                    csWriter.WriteLine($"self = ({enumName}){selfOut};");
                // A thrown error comes back with no result to free.
                errorChannel?.WriteCheck(csWriter);
                csWriter.WriteLine("try");
                csWriter.WriteLine("{");
                csWriter.Indent++;
                csWriter.WriteLine($"var {sliceName} = *(Utf8Slice*){resultPtrName};");
                csWriter.WriteLine($"return {sliceName}.Len > 0");
                csWriter.Indent++;
                csWriter.WriteLine($"? global::System.Text.Encoding.UTF8.GetString((byte*){sliceName}.Ptr, (int){sliceName}.Len)");
                csWriter.WriteLine(": string.Empty;");
                csWriter.Indent--;
                csWriter.Indent--;
                csWriter.WriteLine("}");
                csWriter.WriteLine($"finally {{ PInvoke_SBW_Free({resultPtrName}); }}");
                csWriter.Indent--;
                csWriter.WriteLine("}");
                csWriter.WriteLine();

                // P/Invoke for method
                var pinvokeParams = new List<string> { $"{csUnderlyingType} tag" };
                if (mutating)
                    pinvokeParams.Add($"out {csUnderlyingType} selfOut");
                pinvokeParams.AddRange(memberArgs.PInvokeParams);
                if (errorChannel is not null)
                    pinvokeParams.Add(SimpleEnumErrorChannel.PInvokeParameter);
                csWriter.WriteLine($"[global::System.Runtime.InteropServices.LibraryImport(\"{_wrapperLibName}\", EntryPoint = \"{wrapperSymbol}\")]");
                csWriter.WriteLine($"private static {UnsafeIfPinned(memberArgs)}partial IntPtr PInvoke_{methodPascalName}({PInvokeEmitHelper.DeduplicateCSharpParamNames(string.Join(", ", pinvokeParams))});");
                csWriter.WriteLine();

                EmitFreePInvokeIfNeeded(csWriter, moduleName);
            }
            else
            {
                // Emit extension method
                TypeAnnotationHelper.EmitMainActorMemberHeader(csWriter, mainActor);
                EmitMemberAvailabilityAttributes(csWriter, methodDecl, enumDecl);
                csWriter.WriteLine($"public static {csReturnType} {methodPascalName}({string.Join(", ", csParams)})");
                csWriter.WriteLine("{");
                csWriter.Indent++;
                TypeAnnotationHelper.EmitMainActorGuard(csWriter, mainActor);
                EmitMemberAvailabilityGuard(csWriter, methodDecl, enumDecl, $"{enumName}.{methodPascalName}");

                // Build P/Invoke call arguments: cast enum to underlying type
                var callArgs = new List<string> { SimpleEnumCaseFloors.ToNative(CaseFloorGuardOf(enumDecl, typeDatabase), csUnderlyingType, "self") };
                if (selfOut is not null)
                    callArgs.Add($"out {selfOut}");
                callArgs.AddRange(memberArgs.CallArgs);
                if (errorChannel is not null)
                    callArgs.Add(errorChannel.CallArgument);
                if (selfOut is not null)
                    csWriter.WriteLine($"{csUnderlyingType} {selfOut};");
                errorChannel?.WriteDeclaration(csWriter);
                var writeBack = selfOut is null ? null : new ReceiverWriteBack($"self = ({enumName}){selfOut};", bodyScope.Mint("result"));
                WritePinnedNativeCall(csWriter, memberArgs, () => WriteNativeCallReturn(
                    csWriter, returnsVoid, returnsEnum, enumName, $"PInvoke_{methodPascalName}({string.Join(", ", callArgs)})", errorChannel, writeBack));

                csWriter.Indent--;
                csWriter.WriteLine("}");
                csWriter.WriteLine();

                // Emit P/Invoke declaration
                var pinvokeParams = new List<string> { $"{csUnderlyingType} tag" };
                if (mutating)
                    pinvokeParams.Add($"out {csUnderlyingType} selfOut");
                pinvokeParams.AddRange(memberArgs.PInvokeParams);
                if (errorChannel is not null)
                    pinvokeParams.Add(SimpleEnumErrorChannel.PInvokeParameter);

                var pinvokeReturnType = returnsVoid ? "void" : (returnsEnum ? csUnderlyingType : csReturnType);
                csWriter.WriteLine($"[global::System.Runtime.InteropServices.LibraryImport(\"{_wrapperLibName}\", EntryPoint = \"{wrapperSymbol}\")]");
                if (MarshallingHelpers.IsBoolType(pinvokeReturnType))
                    csWriter.WriteLine(MarshallingHelpers.BoolPInvokeReturnAttribute);
                csWriter.WriteLine($"private static {UnsafeIfPinned(memberArgs)}partial {pinvokeReturnType} PInvoke_{methodPascalName}({PInvokeEmitHelper.DeduplicateCSharpParamNames(string.Join(", ", pinvokeParams))});");
                csWriter.WriteLine();
            }

            EmitErrorHelperPInvokesIfNeeded(csWriter);
            RecordExtensionMember(methodDecl, methodPascalName, csParams, wrapperSymbol, typeDatabase);
            ReportCollector.RecordMemberEmitted(methodDecl);
        }

        /// <summary>
        /// The statics of <paramref name="enumDecl"/> that are async: a static method declared
        /// <c>async</c> or lifted by its global actor, and a static property whose getter is. None
        /// when the enum sits inside a generic type, whose statics take the enclosing type's generic
        /// metadata, which the extensions class, outside that type, has no instantiation to supply.
        /// </summary>
        private static HashSet<BaseDecl> AsyncStaticsOf(EnumDecl enumDecl, List<MethodDecl> staticMethods, List<PropertyDecl> staticProperties)
        {
            var asyncStatics = new HashSet<BaseDecl>(ReferenceEqualityComparer.Instance);
            for (var ancestor = enumDecl.ParentDecl; ancestor is TypeDecl ancestorType; ancestor = ancestorType.ParentDecl)
            {
                if (ancestorType.IsGeneric)
                    return asyncStatics;
            }
            foreach (var method in staticMethods.Where(m => m.IsAsync))
                asyncStatics.Add(method);
            foreach (var property in staticProperties.Where(p => p.Accessors.OfType<GetAccessorDecl>().Any(g => g.Method.IsAsync)))
                asyncStatics.Add(property);
            return asyncStatics;
        }

        /// <summary>
        /// Emits the async statics of an enum projected as a C# enum onto its extensions class, through
        /// the method and property handlers every other type's statics use: an async static has no
        /// receiver, so the C# enum's value form changes nothing about it, and the async bridge (a
        /// Task-returning member whose Swift wrapper awaits the member, on its actor when it is
        /// isolated) is the one a caseless enum's statics already take. The extensions class is a
        /// non-generic static class, so the bridge's callbacks may live in it.
        /// </summary>
        private void EmitSimpleEnumAsyncStatics(CSharpWriter csWriter, SwiftWriter swiftWriter, EnumDecl enumDecl,
            HashSet<BaseDecl> asyncStatics, List<PropertyDecl> instanceProperties, List<PropertyDecl> staticProperties,
            ITypeDatabase typeDatabase, Conductor conductor, TypeHandlerContext context)
        {
            if (asyncStatics.Count == 0)
                return;
            var propertyRenames = NameProvider.ComputePropertyRenames(enumDecl, typeDatabase);
            var staticContext = context with { PInvokeHelperContext = null, PropertyRenames = propertyRenames };
            // The handlers record each member under the enum's C# path; the members are declared on
            // the extensions class, so their records move there once they are emitted.
            var emissionContext = context.GetEmissionContext();
            var recordedBefore = emissionContext.SnapshotMemberRecordKeys();

            foreach (var propertyDecl in staticProperties.Where(asyncStatics.Contains))
            {
                var propOwner = FragmentOwners.ForDecl(propertyDecl);
                using var propCsScope = csWriter.BeginFragment(propOwner);
                using var propSwiftScope = swiftWriter.BeginFragment(propOwner);
                var skipReason = MemberEmissionValidator.CanEmitProperty(propertyDecl, typeDatabase, out var skipDetails, out _);
                if (skipReason != null)
                {
                    ReportCollector.RecordMemberSkipped(propertyDecl, skipReason.Value, skipDetails ?? "");
                    UnsupportedCommentEmitter.EmitMemberSkipped(csWriter, propertyDecl.Name, BindingItemKind.Property,
                        skipReason.Value, skipDetails, containingDecl: propertyDecl.ParentDecl);
                    continue;
                }
                if (!conductor.TryGetPropertyHandler(propertyDecl, out var propertyHandler))
                    continue;
                // Contain one async static property. Escalates to the enum on a sticky fault.
                EmissionSeam.Guard(
                    propertyDecl,
                    RecoveryScope.LeafApi,
                    enumDecl,
                    () =>
                    {
                        var propertyEnv = propertyHandler.Marshal(propertyDecl, typeDatabase);
                        propertyHandler.Emit(csWriter, swiftWriter, propertyEnv, conductor, staticContext);
                    });
            }

            // The extensions class already holds the enum's own properties; an async static method's
            // name must not collide with one.
            var propertyNames = new HashSet<string>(instanceProperties.Concat(staticProperties)
                .Select(p => NameProvider.GetFinalMemberName(NameProvider.GetPropertyName(p, enumDecl), propertyRenames)));
            base.HandleBaseDecl(csWriter, swiftWriter, enumDecl.Methods.Where(asyncStatics.Contains).ToList(),
                conductor, typeDatabase, staticContext, propertyNames);

            if (_simpleEnumExtensionsClassName is not null)
                emissionContext.RehomeMemberRecords(recordedBefore, enumDecl, typeDatabase, _simpleEnumExtensionsClassName);
        }

        /// <summary>
        /// Refuses an <c>async</c> member with a report row. A wrapper here calls its member
        /// synchronously, and the async bridge carries no receiver of a C# enum's value form, so
        /// emitting one would leave a wrapper that does not compile. Async statics take that bridge
        /// instead (<see cref="EmitSimpleEnumAsyncStatics"/>).
        /// </summary>
        private static bool RefuseAsyncMember(MethodDecl methodDecl)
        {
            if (!methodDecl.IsAsync)
                return false;
            ReportCollector.RecordMemberSkipped(methodDecl, SkipReason.UnsupportedSignature,
                "An async member of an enum projected as a C# enum has no async bridge; its extension member is not emitted.");
            return true;
        }

        /// <summary>
        /// Emits the Swift wrapper function for a simple enum instance method.
        /// The wrapper takes a scalar tag, converts to the enum case, calls the method,
        /// and converts any enum return back to scalar.
        /// </summary>
        private void EmitSimpleEnumSwiftWrapper(SwiftWriter swiftWriter, EnumDecl enumDecl,
            MethodDecl methodDecl, string wrapperSymbol, string swiftScalarType,
            string moduleName, bool returnsEnum, bool returnsString = false)
        {
            // A mutating member is called on a copy of the case, which then crosses back through a
            // second slot so the C# receiver (a `ref this`) takes the case the member left.
            bool mutating = methodDecl.IsMutating;
            var enumQualifiedName = enumDecl.SwiftTypeName.ModuleQualifiedName;
            bool throws = methodDecl.Throws;
            // A throwing string result returns nil with the error.
            var returnTypeStr = returnsString ? (throws ? "Swift.UnsafeMutableRawPointer?" : "Swift.UnsafeMutableRawPointer")
                : (returnsEnum ? swiftScalarType : GetSwiftReturnType(methodDecl));

            // Build parameter list: tag + method params
            // Enum-typed params are declared as scalar (matching C# P/Invoke) and converted before the call.
            var swiftParams = new List<string> { $"_ tag: {swiftScalarType}" };
            var paramDecls = methodDecl.CSSignature
                .Skip(1)
                .Where(a => a.Name != "self")
                .ToList();
            // Sibling bindings so a reserved-name escape (e.g. `tag`) also dodges a sibling user
            // binding. The call-value loop reuses the same set, keeping decl and call in sync.
            var siblings = CdeclParamMapper.CollectSiblingBindingNames(paramDecls);
            var selfOut = "__sbSelfOut";
            while (siblings.Contains(selfOut))
                selfOut += "_";
            if (mutating)
                swiftParams.Add($"_ {selfOut}: Swift.UnsafeMutablePointer<{swiftScalarType}>");
            foreach (var param in paramDecls)
            {
                bool isEnumParam = IsSimpleEnumParam(param.SwiftTypeSpec, enumDecl);
                var swiftType = isEnumParam ? swiftScalarType : GetSwiftParamType(param.SwiftTypeSpec, moduleName);
                if (swiftType != null)
                {
                    var label = NameProvider.IsGeneratedArgName(param.Name) ? "_" : param.Name;
                    // Escape only the internal binding token (not the external label) when it
                    // collides with a synthetic injected into this wrapper (e.g. `tag`) OR a sibling
                    // user binding. The call value below escapes the same token identically, keeping
                    // the two in sync.
                    var rawLabel = !string.IsNullOrEmpty(param.PrivateName) ? param.PrivateName : param.Name;
                    var binding = NameProvider.EscapeReservedSwiftWrapperLabel(
                        rawLabel, CdeclParamMapper.ExcludeSelf(siblings, rawLabel));
                    swiftParams.Add(IsStringParam(param.SwiftTypeSpec)
                        ? Utf8StringCdeclParams(StripSwiftBackticks(binding))
                        : $"{label} {binding}: {swiftType}");
                }
            }
            if (throws)
            {
                swiftParams.Add(SwiftErrorOutParameter);
                ErrorDescriptionEmitter.EmitIfNeeded(swiftWriter, moduleName, _simpleEnumEmissionContext);
            }

            // Emit availability annotations from the enum, member, and ancestor chain.
            // @_cdecl wrappers are top-level functions and don't inherit enclosing type availability.
            var availability = WrapperEmitterHelpers.MergeAvailability(methodDecl.AvailabilityAnnotations, enumDecl);
            WrapperEmitterHelpers.EmitSwiftAvailability(swiftWriter, availability);
            // The wrapper calls the member synchronously; a main-actor enum's members are isolated.
            WrapperEmitterHelpers.EmitMainActorIfNeeded(
                swiftWriter, enumDecl, methodDecl.IsMainActorIsolated, methodDecl.IsNonisolated);

            swiftWriter.WriteLine($"@_cdecl(\"{wrapperSymbol}\")");
            swiftWriter.WriteLine($"public func _sbw_{GetSwiftWrapperIdentifierPath(enumDecl)}_{methodDecl.Name}({string.Join(", ", swiftParams)}) -> {returnTypeStr} {{");
            swiftWriter.Indent++;

            // Convert the incoming scalar to the enum case via a switch keyed on
            // GetCaseMarshalScalar — the SAME value the C# enum member carries, so the cast
            // C# performs (`(underlying)self`) and this switch agree by construction. For
            // integral RawRepresentable enums that scalar is the real Swift raw value (e.g.
            // 17009); otherwise it is the declaration-order tag.
            EmitTagToEnumSwitch(swiftWriter, enumDecl, enumQualifiedName, swiftScalarType, mutable: mutating);
            if (mutating)
            {
                // Whatever way the member leaves (a return or a throw, after which Swift keeps the
                // mutation too), the case it left crosses back.
                var tagOf = selfOut + "Tag";
                swiftWriter.WriteLine($"func {tagOf}(_ result: {enumQualifiedName}) -> {swiftScalarType} {{");
                swiftWriter.Indent++;
                EmitEnumToTagSwitch(swiftWriter, enumDecl, enumQualifiedName, "result", swiftScalarType);
                swiftWriter.Indent--;
                swiftWriter.WriteLine("}");
                swiftWriter.WriteLine($"defer {{ {selfOut}.pointee = {tagOf}({SwiftCaseLocal}) }}");
            }

            // Build method call with arguments, converting enum-typed scalar params back to enum
            var callArgs = new List<string>();
            foreach (var param in paramDecls)
            {
                bool isEnumParam = IsSimpleEnumParam(param.SwiftTypeSpec, enumDecl);
                var label = NameProvider.IsGeneratedArgName(param.Name) ? "" : $"{NameProvider.StripCSharpKeywordPrefix(param.Name)}: ";
                // Escape identically to the param-decl loop (same sibling set, self-excluded).
                var rawLabel = !string.IsNullOrEmpty(param.PrivateName) ? param.PrivateName : param.Name;
                var argExpr = NameProvider.EscapeReservedSwiftWrapperLabel(
                    rawLabel, CdeclParamMapper.ExcludeSelf(siblings, rawLabel));
                if (isEnumParam)
                    argExpr = EmitEnumParamConversion(enumDecl, enumQualifiedName, swiftScalarType, argExpr);
                else if (IsStringParam(param.SwiftTypeSpec))
                    argExpr = Utf8StringCdeclArgument(StripSwiftBackticks(argExpr));
                callArgs.Add($"{label}{argExpr}");
            }

            var callStr = callArgs.Count > 0
                ? $"{SwiftCaseLocal}.{NameProvider.ParserNameToSwift(methodDecl)}({string.Join(", ", callArgs)})"
                : $"{SwiftCaseLocal}.{NameProvider.ParserNameToSwift(methodDecl)}()";

            WriteSwiftMethodBody(swiftWriter, enumDecl, enumQualifiedName, swiftScalarType, callStr, returnTypeStr,
                throws, returnsEnum, returnsString);

            swiftWriter.Indent--;
            swiftWriter.WriteLine("}");
            swiftWriter.WriteLine();
        }

        /// <summary>
        /// The Swift local <see cref="EmitTagToEnumSwitch"/> binds the case to, which every wrapper
        /// then reads. Reserved, so a member parameter (a method's `value`, say) cannot shadow or
        /// redeclare it.
        /// </summary>
        internal const string SwiftCaseLocal = "__sbSelf";

        /// <summary>
        /// Emits a Swift switch statement that converts a scalar tag to an enum case.
        /// <paramref name="noCaseStatement"/>, when given, is what an enum crossing by case identity
        /// does with a value that names no case (a caller with a channel to report it); without one
        /// the wrapper traps.
        /// </summary>
        private void EmitTagToEnumSwitch(SwiftWriter swiftWriter, EnumDecl enumDecl,
            string enumQualifiedName, string swiftScalarType, string? noCaseStatement = null, bool mutable = false)
        {
            // A mutating member is called on a variable, whose final case the wrapper hands back.
            var binding = mutable ? "var" : "let";
            // An enum crossing by case identity maps through its shared helpers, which also carry a
            // case the binding does not know (SimpleEnumCrossing).
            if (SimpleEnumCrossing.GetCaseMap(enumDecl) is { Cases: not null } caseMap)
            {
                swiftWriter.WriteLine($"guard {binding} {SwiftCaseLocal} = {SimpleEnumCrossing.ScalarToOptionalCase(caseMap, enumQualifiedName, "tag")} else {{ "
                    + (noCaseStatement ?? $"Swift.preconditionFailure(\"[SwiftBindings] \\(tag) names no case of {enumQualifiedName}\")") + " }");
                return;
            }
            swiftWriter.WriteLine($"{binding} {SwiftCaseLocal}: {enumQualifiedName}");
            swiftWriter.WriteLine("switch tag {");
            foreach (var caseDecl in enumDecl.Cases)
            {
                var tag = enumDecl.GetCaseMarshalScalar(caseDecl);
                // Skip @_spi-protected cases (inaccessible without @_spi import) and unavailable ones
                // (Swift refuses to name them).
                if (!caseDecl.IsNameable)
                {
                    swiftWriter.WriteLine($"case {tag}: Swift.fatalError(\"[SwiftBindings] Case at index \\({tag}) {UnnameableCaseNote(caseDecl)}\")");
                    continue;
                }
                var caseName = NameProvider.EscapeSwiftKeyword(caseDecl.Name);
                var caseAvailability = GetTighterCaseAvailability(caseDecl, enumDecl);
                if (caseAvailability.Count > 0)
                {
                    var clause = BuildIfAvailableClause(caseAvailability);
                    swiftWriter.WriteLine($"case {tag}:");
                    swiftWriter.Indent++;
                    swiftWriter.WriteLine($"if #available({clause}) {{");
                    swiftWriter.Indent++;
                    swiftWriter.WriteLine($"{SwiftCaseLocal} = .{caseName}");
                    swiftWriter.Indent--;
                    swiftWriter.WriteLine("} else {");
                    swiftWriter.Indent++;
                    swiftWriter.WriteLine($"Swift.fatalError(\"[SwiftBindings] Case {caseDecl.Name} requires a newer OS version\")");
                    swiftWriter.Indent--;
                    swiftWriter.WriteLine("}");
                    swiftWriter.Indent--;
                    continue;
                }
                swiftWriter.WriteLine($"case {tag}: {SwiftCaseLocal} = .{caseName}");
            }
            swiftWriter.WriteLine($"default: Swift.fatalError(\"[SwiftBindings] Invalid enum tag\")");
            swiftWriter.WriteLine("}");
        }

        /// <summary>
        /// Emits a Swift switch statement that converts an enum case to a scalar tag.
        /// </summary>
        private void EmitEnumToTagSwitch(SwiftWriter swiftWriter, EnumDecl enumDecl,
            string enumQualifiedName, string varName, string swiftScalarType, string? unnamedCaseStatement = null)
        {
            // An enum crossing by case identity maps through its shared helpers, which carry a case the
            // binding does not know as its unnamed value (FromRawValue of a hidden case's raw value
            // finds that case, as Swift does).
            if (SimpleEnumCrossing.GetCaseMap(enumDecl) is { Cases: not null } caseMap)
            {
                swiftWriter.WriteLine($"return {SimpleEnumCrossing.CaseToScalar(caseMap, enumQualifiedName, swiftScalarType, varName)}");
                return;
            }
            swiftWriter.WriteLine($"switch {varName} {{");
            foreach (var caseDecl in enumDecl.Cases)
            {
                // Skip @_spi-protected cases (inaccessible without @_spi import) and unavailable ones
                // (Swift refuses to name them).
                if (!caseDecl.IsNameable)
                    continue;
                var tag = enumDecl.GetCaseMarshalScalar(caseDecl);
                swiftWriter.WriteLine($"case .{NameProvider.EscapeSwiftKeyword(caseDecl.Name)}: return {tag}");
            }
            // A caller with a statement for a case the switch skips gets a default for it (the
            // switch is not exhaustive without the @_spi or unavailable cases).
            if (unnamedCaseStatement != null && enumDecl.Cases.Any(c => !c.IsNameable))
            {
                swiftWriter.WriteLine($"default: {unnamedCaseStatement}");
            }
            // Cases introduced in newer OS versions add a @unknown default implicitly
            // (the switch is no longer exhaustive on the older deployment target).
            else if (enumDecl.Cases.Any(c => GetTighterCaseAvailability(c, enumDecl).Count > 0))
            {
                swiftWriter.WriteLine("@unknown default: Swift.fatalError(\"[SwiftBindings] Unknown enum case\")");
            }
            swiftWriter.WriteLine("}");
        }

        /// <summary>
        /// Returns the case's availability annotations only when they introduce a tighter
        /// platform intro than the parent enum — i.e., cases that require a newer OS version
        /// than the enum itself. Returns empty when the case inherits the enum's intros.
        /// Used by <see cref="EmitTagToEnumSwitch"/> and <see cref="EnumParamConversionArm"/> to emit
        /// <c>#available</c> guards. A platform appears once, at its highest floor: a case can carry
        /// a declared floor and an inferred one for the same platform, and Swift rejects an
        /// <c>#available</c> naming a platform twice.
        /// </summary>
        internal static List<AvailabilityAnnotation> GetTighterCaseAvailability(EnumCaseDecl caseDecl, EnumDecl enumDecl)
        {
            var result = new List<AvailabilityAnnotation>();
            if (caseDecl.AvailabilityAnnotations is not { Count: > 0 } caseAvail)
                return result;

            foreach (var ca in HighestPerPlatform(caseAvail))
            {
                // Skip if the enum itself introduces the same-or-newer version on this platform.
                var parentVersion = HighestPerPlatform(enumDecl.AvailabilityAnnotations).FirstOrDefault(pa =>
                    string.Equals(pa.Platform, ca.Platform, StringComparison.OrdinalIgnoreCase))?.IntroducedVersion;
                if (parentVersion != null && CompareSwiftVersions(parentVersion, ca.IntroducedVersion!) >= 0)
                    continue;
                result.Add(ca);
            }
            return result;
        }

        /// <summary>The introducing annotations, one per platform: the highest, in first-seen order.</summary>
        private static List<AvailabilityAnnotation> HighestPerPlatform(IEnumerable<AvailabilityAnnotation>? annotations)
        {
            var result = new List<AvailabilityAnnotation>();
            foreach (var annotation in annotations ?? [])
            {
                if (annotation.Platform == null || annotation.IntroducedVersion == null)
                    continue;
                var index = result.FindIndex(r => string.Equals(r.Platform, annotation.Platform, StringComparison.OrdinalIgnoreCase));
                if (index < 0)
                    result.Add(annotation);
                else if (CompareSwiftVersions(annotation.IntroducedVersion, result[index].IntroducedVersion!) > 0)
                    result[index] = annotation;
            }
            return result;
        }

        internal static string BuildIfAvailableClause(List<AvailabilityAnnotation> annotations)
        {
            var parts = annotations
                .Where(a => a.Platform != null && a.IntroducedVersion != null)
                .Select(a => $"{a.Platform} {a.IntroducedVersion}")
                .ToList();
            parts.Add("*");
            return string.Join(", ", parts);
        }

        private static int CompareSwiftVersions(string a, string b)
        {
            var aParts = a.Split('.').Select(p => int.TryParse(p, out var v) ? v : 0).ToArray();
            var bParts = b.Split('.').Select(p => int.TryParse(p, out var v) ? v : 0).ToArray();
            int n = Math.Max(aParts.Length, bParts.Length);
            for (int i = 0; i < n; i++)
            {
                int ai = i < aParts.Length ? aParts[i] : 0;
                int bi = i < bParts.Length ? bParts[i] : 0;
                if (ai != bi) return ai.CompareTo(bi);
            }
            return 0;
        }

        /// <summary>
        /// Emits an instance property as a static extension getter method.
        /// Setters are not supported — C# extension methods receive a copy of the value type,
        /// so mutations cannot propagate back to the caller.
        /// </summary>
        private void EmitSimpleEnumExtensionProperty(CSharpWriter csWriter, SwiftWriter swiftWriter,
            EnumDecl enumDecl, string enumName, PropertyDecl propertyDecl, ModuleDecl moduleDecl,
            ITypeDatabase typeDatabase, string csUnderlyingType, string swiftScalarType)
        {
            var moduleName = moduleDecl.Name;
            var propertyPascalName = NameProvider.GetPropertyBaseName(propertyDecl);

            // Record setter as skipped if present
            if (propertyDecl.Accessors.Any(a => a is SetAccessorDecl))
            {
                ReportCollector.RecordMemberSkipped(propertyDecl,
                    SkipReason.UnsupportedType, "Setters on value-type enums cannot propagate mutations via extension methods.",
                    accessor: AccessorKind.Setter);
            }

            // Get the getter accessor
            var getter = propertyDecl.Accessors.OfType<GetAccessorDecl>().FirstOrDefault();
            if (getter == null)
            {
                ReportCollector.RecordMemberSkipped(propertyDecl,
                    SkipReason.UnsupportedType, "Property has no getter accessor.");
                return;
            }
            // An async getter binds through the enum-receiver async bridge.
            if (getter.Method.IsAsync)
            {
                EmitSimpleEnumAsyncInstanceMember(csWriter, swiftWriter, enumDecl, enumName, getter.Method, propertyDecl,
                    moduleDecl, typeDatabase, csUnderlyingType, swiftScalarType);
                return;
            }
            bool throws = getter.Method.Throws;

            // Determine return type
            var returnTypeSpec = propertyDecl.SwiftTypeSpec;
            bool returnsEnum = IsSimpleEnumReturn(returnTypeSpec, enumDecl, typeDatabase);
            bool returnsString = IsStringReturn(returnTypeSpec);
            bool returnsOptionalString = IsOptionalStringReturn(returnTypeSpec);

            string csReturnType;
            if (returnsEnum)
                csReturnType = enumName;
            else if (returnsString)
                csReturnType = "string";
            else if (returnsOptionalString)
                csReturnType = "string?";
            else
            {
                csReturnType = GetSimpleReturnType(returnTypeSpec!, typeDatabase) ?? null!;
                if (csReturnType == null)
                {
                    ReportCollector.RecordMemberSkipped(propertyDecl,
                        SkipReason.UnsupportedSignature, "Property return type is unsupported for simple enum extension.");
                    return;
                }
            }

            // Compute wrapper symbol
            var getterMangledName = getter.Method.MangledName;
            var wrapperSymbol = $"SBW_{moduleName}_{enumName}_get_{propertyDecl.Name}_{DeterministicHash8(getterMangledName)}";
            // simple-enum instance property getter. The `_get_`
            // infix and per-enum scoping make this symbol structurally distinct from
            // method wrappers and from non-simple-enum property wrappers. Per-kind
            // property bucket is collision-safe. This path emits a getter only (the `_get_`
            // infix), so the id carries the getter accessor axis.
            _simpleEnumEmissionContext?.TryAddPropertyWrapperSymbol(wrapperSymbol, DeclIdFactory.ForProperty(propertyDecl, AccessorKind.Getter));

            // Emit Swift wrapper
            EmitSimpleEnumPropertySwiftWrapper(swiftWriter, enumDecl, propertyDecl, wrapperSymbol,
                swiftScalarType, moduleName, returnsEnum, returnsString, returnsOptionalString, throws);
            // The Swift wrapper above is written @MainActor off the same decision.
            var mainActor = TypeAnnotationHelper.NeedsMainActorSurfacing(
                enumDecl, propertyDecl.IsMainActorIsolated, propertyDecl.IsNonisolated);

            // Emit C# extension getter method
            if (returnsString || returnsOptionalString)
            {
                // Utf8Slice struct is shared at module level
                EmitStringReturnExtensionMethod(csWriter, enumName, propertyPascalName,
                    wrapperSymbol, csUnderlyingType, moduleName, isStatic: false, isNullable: returnsOptionalString,
                    mainActor: mainActor, availabilityMember: propertyDecl, enumDecl: enumDecl,
                    caseFloorGuard: CaseFloorGuardOf(enumDecl, typeDatabase), throws: throws);
            }
            else
            {
                TypeAnnotationHelper.EmitMainActorMemberHeader(csWriter, mainActor);
                EmitMemberAvailabilityAttributes(csWriter, propertyDecl, enumDecl);
                csWriter.WriteLine($"public static {csReturnType} Get{propertyPascalName}(this {enumName} self)");
                csWriter.WriteLine("{");
                csWriter.Indent++;
                TypeAnnotationHelper.EmitMainActorGuard(csWriter, mainActor);
                EmitMemberAvailabilityGuard(csWriter, propertyDecl, enumDecl, $"{enumName}.{propertyPascalName}");

                var errorChannel = PlanErrorChannel(throws, moduleName, new SyntheticNameScope(["self"]));
                var callArgs = SimpleEnumCaseFloors.ToNative(CaseFloorGuardOf(enumDecl, typeDatabase), csUnderlyingType, "self");
                if (errorChannel is not null)
                    callArgs += ", " + errorChannel.CallArgument;
                errorChannel?.WriteDeclaration(csWriter);
                WriteNativeCallReturn(csWriter, returnsVoid: false, returnsEnum, enumName,
                    $"PInvoke_Get{propertyPascalName}({callArgs})", errorChannel);

                csWriter.Indent--;
                csWriter.WriteLine("}");
                csWriter.WriteLine();

                // P/Invoke
                var pinvokeReturnType = returnsEnum ? csUnderlyingType : csReturnType;
                var pinvokeParams = $"{csUnderlyingType} tag" + (throws ? ", " + SimpleEnumErrorChannel.PInvokeParameter : "");
                csWriter.WriteLine($"[global::System.Runtime.InteropServices.LibraryImport(\"{_wrapperLibName}\", EntryPoint = \"{wrapperSymbol}\")]");
                if (MarshallingHelpers.IsBoolType(pinvokeReturnType))
                    csWriter.WriteLine(MarshallingHelpers.BoolPInvokeReturnAttribute);
                csWriter.WriteLine($"private static partial {pinvokeReturnType} PInvoke_Get{propertyPascalName}({pinvokeParams});");
                csWriter.WriteLine();
            }

            EmitErrorHelperPInvokesIfNeeded(csWriter);
            RecordExtensionMember(propertyDecl, $"Get{propertyPascalName}", [$"this {enumName} self"], wrapperSymbol, typeDatabase);
            ReportCollector.RecordMemberEmitted(propertyDecl);
        }

        /// <summary>
        /// Emits a static method in the extensions class.
        /// </summary>
        private void EmitSimpleEnumStaticMethod(CSharpWriter csWriter, SwiftWriter swiftWriter,
            EnumDecl enumDecl, string enumName, MethodDecl methodDecl, ModuleDecl moduleDecl,
            ITypeDatabase typeDatabase, string csUnderlyingType, string swiftScalarType)
        {
            var moduleName = moduleDecl.Name;
            var methodPascalName = NameProvider.ToPascalCase(methodDecl.Name);
            if (RefuseAsyncMember(methodDecl))
                return;
            bool throws = methodDecl.Throws;

            // Determine return type
            var returnTypeSpec = methodDecl.CSSignature.FirstOrDefault()?.SwiftTypeSpec;
            bool returnsEnum = IsSimpleEnumReturn(returnTypeSpec, enumDecl, typeDatabase);
            bool returnsVoid = returnTypeSpec == null || IsVoidReturn(returnTypeSpec);
            bool returnsString = !returnsVoid && IsStringReturn(returnTypeSpec);

            string csReturnType;
            if (returnsVoid)
                csReturnType = "void";
            else if (returnsEnum)
                csReturnType = enumName;
            else if (returnsString)
                csReturnType = "string";
            else
            {
                csReturnType = GetSimpleReturnType(returnTypeSpec!, typeDatabase) ?? null!;
                if (csReturnType == null)
                {
                    ReportCollector.RecordMemberSkipped(methodDecl,
                        SkipReason.UnsupportedSignature, "Return type is unsupported for simple enum static method.");
                    return;
                }
            }

            // Validate parameters (skip index 0 = return type, skip self)
            var paramDecls = methodDecl.CSSignature
                .Skip(1)
                .Where(a => a.Name != "self")
                .ToList();

            var csParams = new List<string>();
            foreach (var param in paramDecls)
            {
                bool isEnumParam = IsSimpleEnumParam(param.SwiftTypeSpec, enumDecl);
                var paramType = isEnumParam ? enumName : GetSimpleParamType(param.SwiftTypeSpec, typeDatabase);
                if (paramType == null)
                {
                    ReportCollector.RecordMemberSkipped(methodDecl,
                        SkipReason.UnsupportedSignature, $"Parameter '{param.Name}' has unsupported type for simple enum static method.");
                    return;
                }
                csParams.Add($"{paramType} {NameProvider.GetCSharpParameterName(param)}");
            }

            // Emit Swift wrapper
            var wrapperSymbol = $"SBW_{moduleName}_{enumName}_{methodDecl.Name}_{DeterministicHash8(methodDecl.MangledName)}";
            // simple-enum static method — same per-enum scoping as
            // the instance method path; static-vs-instance distinction is encoded in the
            // mangled-name hash. Per-kind method bucket is collision-safe.
            _simpleEnumEmissionContext?.TryAddMethodWrapperSymbol(wrapperSymbol, DeclIdFactory.ForMethod(methodDecl));
            EmitSimpleEnumStaticMethodSwiftWrapper(swiftWriter, enumDecl, methodDecl, wrapperSymbol,
                swiftScalarType, moduleName, returnsEnum, returnsString);
            // The Swift wrapper above is written @MainActor off the same decision.
            var mainActor = TypeAnnotationHelper.NeedsMainActorSurfacing(
                enumDecl, methodDecl.IsMainActorIsolated, methodDecl.IsNonisolated);

            if (returnsString)
            {
                // String return: use Utf8Slice pattern
                // Utf8Slice struct is shared at module level
                EmitStringReturnStaticMethod(csWriter, enumName, methodPascalName,
                    wrapperSymbol, csUnderlyingType, moduleName, paramDecls, enumDecl, typeDatabase, mainActor,
                    availabilityMember: methodDecl, throws: throws);
            }
            else
            {
                // Emit C# static method (NOT extension method — no `this`)
                TypeAnnotationHelper.EmitMainActorMemberHeader(csWriter, mainActor);
                EmitMemberAvailabilityAttributes(csWriter, methodDecl, enumDecl);
                csWriter.WriteLine($"public static {csReturnType} {methodPascalName}({string.Join(", ", csParams)})");
                csWriter.WriteLine("{");
                csWriter.Indent++;
                TypeAnnotationHelper.EmitMainActorGuard(csWriter, mainActor);
                EmitMemberAvailabilityGuard(csWriter, methodDecl, enumDecl, $"{enumName}.{methodPascalName}");

                // Build P/Invoke call arguments
                var bodyScope = new SyntheticNameScope(paramDecls.Select(NameProvider.GetCSharpParameterName));
                var memberArgs = PlanMemberArguments(paramDecls, enumDecl, typeDatabase, csUnderlyingType, bodyScope);
                var errorChannel = PlanErrorChannel(throws, moduleName, bodyScope);
                var callArgs = new List<string>(memberArgs.CallArgs);
                if (errorChannel is not null)
                    callArgs.Add(errorChannel.CallArgument);
                errorChannel?.WriteDeclaration(csWriter);
                WritePinnedNativeCall(csWriter, memberArgs, () => WriteNativeCallReturn(
                    csWriter, returnsVoid, returnsEnum, enumName, $"PInvoke_{methodPascalName}({string.Join(", ", callArgs)})", errorChannel));

                csWriter.Indent--;
                csWriter.WriteLine("}");
                csWriter.WriteLine();

                // Emit P/Invoke
                var pinvokeParams = new List<string>(memberArgs.PInvokeParams);
                if (errorChannel is not null)
                    pinvokeParams.Add(SimpleEnumErrorChannel.PInvokeParameter);

                var pinvokeReturnType = returnsVoid ? "void" : (returnsEnum ? csUnderlyingType : csReturnType);
                csWriter.WriteLine($"[global::System.Runtime.InteropServices.LibraryImport(\"{_wrapperLibName}\", EntryPoint = \"{wrapperSymbol}\")]");
                if (MarshallingHelpers.IsBoolType(pinvokeReturnType))
                    csWriter.WriteLine(MarshallingHelpers.BoolPInvokeReturnAttribute);
                csWriter.WriteLine($"private static {UnsafeIfPinned(memberArgs)}partial {pinvokeReturnType} PInvoke_{methodPascalName}({PInvokeEmitHelper.DeduplicateCSharpParamNames(string.Join(", ", pinvokeParams))});");
                csWriter.WriteLine();
            }

            EmitErrorHelperPInvokesIfNeeded(csWriter);
            RecordExtensionMember(methodDecl, methodPascalName, csParams, wrapperSymbol, typeDatabase);
            ReportCollector.RecordMemberEmitted(methodDecl);
        }

        /// <summary>
        /// Emits a static property in the extensions class.
        /// </summary>
        private void EmitSimpleEnumStaticProperty(CSharpWriter csWriter, SwiftWriter swiftWriter,
            EnumDecl enumDecl, string enumName, PropertyDecl propertyDecl, ModuleDecl moduleDecl,
            ITypeDatabase typeDatabase, string csUnderlyingType, string swiftScalarType)
        {
            var moduleName = moduleDecl.Name;
            var propertyPascalName = NameProvider.GetPropertyBaseName(propertyDecl);

            // Record setter as skipped if present
            if (propertyDecl.Accessors.Any(a => a is SetAccessorDecl))
            {
                ReportCollector.RecordMemberSkipped(propertyDecl,
                    SkipReason.UnsupportedType, "Setters on value-type enums cannot propagate mutations via extension methods.",
                    accessor: AccessorKind.Setter);
            }

            var getter = propertyDecl.Accessors.OfType<GetAccessorDecl>().FirstOrDefault();
            if (getter == null)
            {
                ReportCollector.RecordMemberSkipped(propertyDecl,
                    SkipReason.UnsupportedType, "Property has no getter accessor.");
                return;
            }
            if (getter.Method.IsAsync)
            {
                ReportCollector.RecordMemberSkipped(propertyDecl, SkipReason.AsyncProperty,
                    "An async property of an enum projected as a C# enum has no async bridge; its accessor is not emitted.");
                return;
            }
            bool throws = getter.Method.Throws;

            var returnTypeSpec = propertyDecl.SwiftTypeSpec;
            bool returnsEnum = IsSimpleEnumReturn(returnTypeSpec, enumDecl, typeDatabase);
            bool returnsString = IsStringReturn(returnTypeSpec);
            bool returnsOptionalString = IsOptionalStringReturn(returnTypeSpec);

            string csReturnType;
            if (returnsEnum)
                csReturnType = enumName;
            else if (returnsString)
                csReturnType = "string";
            else if (returnsOptionalString)
                csReturnType = "string?";
            else
            {
                csReturnType = GetSimpleReturnType(returnTypeSpec!, typeDatabase) ?? null!;
                if (csReturnType == null)
                {
                    ReportCollector.RecordMemberSkipped(propertyDecl,
                        SkipReason.UnsupportedSignature, "Static property return type is unsupported for simple enum extension.");
                    return;
                }
            }

            var getterMangledName = getter.Method.MangledName;
            var wrapperSymbol = $"SBW_{moduleName}_{enumName}_get_{propertyDecl.Name}_{DeterministicHash8(getterMangledName)}";
            // simple-enum static property getter — same per-enum
            // scoping as the instance variant; static-vs-instance distinction is encoded
            // in the getter's mangled-name hash. Per-kind property bucket is collision-safe.
            // Getter-only path, so the id carries the getter accessor axis; the static-vs-instance
            // split is already on the id's discriminator.
            _simpleEnumEmissionContext?.TryAddPropertyWrapperSymbol(wrapperSymbol, DeclIdFactory.ForProperty(propertyDecl, AccessorKind.Getter));

            // Emit Swift wrapper (no tag param for static)
            EmitSimpleEnumStaticPropertySwiftWrapper(swiftWriter, enumDecl, propertyDecl, wrapperSymbol,
                swiftScalarType, moduleName, returnsEnum, returnsString, returnsOptionalString, throws);
            // The Swift wrapper above is written @MainActor off the same decision.
            var mainActor = TypeAnnotationHelper.NeedsMainActorSurfacing(
                enumDecl, propertyDecl.IsMainActorIsolated, propertyDecl.IsNonisolated);

            if (returnsString || returnsOptionalString)
            {
                // Utf8Slice struct is shared at module level
                EmitStringReturnStaticPropertyAccessor(csWriter, enumName, propertyPascalName,
                    wrapperSymbol, moduleName, isNullable: returnsOptionalString, mainActor: mainActor,
                    availabilityMember: propertyDecl, enumDecl: enumDecl, throws: throws);
            }
            else
            {
                // Emit C# static property
                var pinvokeReturnType = returnsEnum ? csUnderlyingType : csReturnType;
                var valueExpr = returnsEnum
                    ? $"({enumName})PInvoke_Get{propertyPascalName}()"
                    : $"PInvoke_Get{propertyPascalName}()";

                TypeAnnotationHelper.EmitMainActorMemberHeader(csWriter, mainActor);
                EmitMemberAvailabilityAttributes(csWriter, propertyDecl, enumDecl);
                if (mainActor || throws || NeedsMemberAvailabilityGuard(propertyDecl, enumDecl))
                {
                    // The guards and the error check need a statement body, which an
                    // expression-bodied property lacks.
                    csWriter.WriteLine($"public static {csReturnType} {propertyPascalName}");
                    csWriter.WriteLine("{");
                    csWriter.Indent++;
                    csWriter.WriteLine("get");
                    csWriter.WriteLine("{");
                    csWriter.Indent++;
                    TypeAnnotationHelper.EmitMainActorGuard(csWriter, mainActor);
                    EmitMemberAvailabilityGuard(csWriter, propertyDecl, enumDecl, $"{enumName}.{propertyPascalName}");
                    var errorChannel = PlanErrorChannel(throws, moduleName, new SyntheticNameScope([]));
                    if (errorChannel is not null)
                    {
                        errorChannel.WriteDeclaration(csWriter);
                        WriteNativeCallReturn(csWriter, returnsVoid: false, returnsEnum, enumName,
                            $"PInvoke_Get{propertyPascalName}({errorChannel.CallArgument})", errorChannel);
                    }
                    else
                        csWriter.WriteLine($"return {valueExpr};");
                    csWriter.Indent--;
                    csWriter.WriteLine("}");
                    csWriter.Indent--;
                    csWriter.WriteLine("}");
                }
                else
                {
                    csWriter.WriteLine($"public static {csReturnType} {propertyPascalName} => {valueExpr};");
                }
                csWriter.WriteLine();

                // P/Invoke
                csWriter.WriteLine($"[global::System.Runtime.InteropServices.LibraryImport(\"{_wrapperLibName}\", EntryPoint = \"{wrapperSymbol}\")]");
                if (MarshallingHelpers.IsBoolType(pinvokeReturnType))
                    csWriter.WriteLine(MarshallingHelpers.BoolPInvokeReturnAttribute);
                csWriter.WriteLine($"private static partial {pinvokeReturnType} PInvoke_Get{propertyPascalName}({(throws ? SimpleEnumErrorChannel.PInvokeParameter : "")});");
                csWriter.WriteLine();
            }

            EmitErrorHelperPInvokesIfNeeded(csWriter);
            RecordExtensionMember(propertyDecl, propertyPascalName, null, wrapperSymbol, typeDatabase);
            ReportCollector.RecordMemberEmitted(propertyDecl);
        }

        /// <summary>
        /// Emits CaseIterable AllCases property as a pure C# implementation.
        /// </summary>
        private static void EmitCaseIterableAllCases(CSharpWriter csWriter, EnumDecl enumDecl, string enumName)
        {
            csWriter.WriteLine("/// <summary>Returns all cases of the enum.</summary>");
            EmitEnumFloorAttributes(csWriter, enumDecl);
            csWriter.WriteLine($"public static global::System.Collections.Generic.IReadOnlyList<{enumName}> AllCases {{ get; }} =");
            csWriter.Indent++;
            csWriter.WriteLine($"global::System.Array.AsReadOnly(Enum.GetValues<{enumName}>());");
            csWriter.Indent--;
            csWriter.WriteLine();
        }

        // === Helper Methods for Simple Enum Emission ===

        /// <summary>
        /// Builds a Swift-identifier-safe path that disambiguates nested enums sharing the
        /// same leaf name across sibling parent types. For a top-level enum the path is just
        /// the enum name, but a nested enum like <c>RoomPlan.RoomBuilder.BuildError</c> becomes
        /// <c>RoomBuilder_BuildError</c> so its wrapper functions do not collide with a
        /// sibling <c>RoomPlan.StructureBuilder.BuildError</c>'s wrappers.
        /// </summary>
        private static string GetSwiftWrapperIdentifierPath(EnumDecl enumDecl)
        {
            var qualified = enumDecl.SwiftTypeName.ModuleQualifiedName;
            var dot = qualified.IndexOf('.');
            if (dot < 0)
                return qualified;
            return qualified.Substring(dot + 1).Replace('.', '_');
        }

        /// <summary>
        /// Checks whether a TypeSpec represents a Swift.String return.
        /// </summary>
        private static bool IsStringReturn(TypeSpec? typeSpec)
        {
            return typeSpec is NamedTypeSpec named && named.Name == "Swift.String";
        }

        /// <summary>
        /// Checks whether a TypeSpec represents a Swift.Optional&lt;Swift.String&gt; return.
        /// Used for LocalizedError conformance (errorDescription, failureReason, etc.).
        /// </summary>
        private static bool IsOptionalStringReturn(TypeSpec? typeSpec)
        {
            return typeSpec is NamedTypeSpec named
                && named.Name == "Swift.Optional"
                && named.GenericParameters.Count == 1
                && IsStringReturn(named.GenericParameters[0]);
        }

        /// <summary>
        /// True if the type is either Swift.String or Swift.Optional&lt;Swift.String&gt;.
        /// Both are emitted via the Utf8Slice path; nullable returns check for IntPtr.Zero.
        /// </summary>
        private static bool IsStringOrOptionalStringReturn(TypeSpec? typeSpec) =>
            IsStringReturn(typeSpec) || IsOptionalStringReturn(typeSpec);

        /// <summary>
        /// The <c>Require</c> method this enum's values pass through on their way to Swift
        /// (<see cref="SimpleEnumCaseFloors"/>), as its type record names it; null when no case is
        /// floored above the enum.
        /// </summary>
        private static string? CaseFloorGuardOf(EnumDecl enumDecl, ITypeDatabase typeDatabase)
            => typeDatabase.TryGetTypeRecord(enumDecl.SwiftTypeName, out var record)
               && record.Flags.HasFlag(TypeRecordFlags.SimpleEnum)
                ? record.CaseFloorGuard
                : null;

        /// <summary>
        /// Checks whether a TypeSpec represents a parameter of the same enum type.
        /// </summary>
        private static bool IsSimpleEnumParam(TypeSpec typeSpec, EnumDecl enumDecl)
        {
            return typeSpec is NamedTypeSpec named && named.NameWithoutModule == SwiftDeclSpelling.SwiftSpelledName(enumDecl);
        }

        /// <summary>
        /// Whether a parameter of a simple enum's own member is a Swift <c>String</c>. A <c>@_cdecl</c>
        /// function cannot take one, so such a parameter crosses as its UTF-8 bytes and their count
        /// (<see cref="PlanMemberArguments"/> on the C# side, <see cref="Utf8StringCdeclParams"/> and
        /// <see cref="Utf8StringCdeclArgument"/> on the Swift side).
        /// </summary>
        private static bool IsStringParam(TypeSpec? typeSpec) => typeSpec is NamedTypeSpec { Name: "Swift.String" };

        // A backticked binding (a Swift keyword) loses its backticks once suffixed: `in` + Utf8Ptr is inUtf8Ptr.
        private static string StripSwiftBackticks(string binding) => binding.Trim('`');

        /// <summary>The two <c>@_cdecl</c> parameters a <c>String</c> parameter crosses as.</summary>
        private static string Utf8StringCdeclParams(string binding)
            => $"_ {binding}Utf8Ptr: Swift.UnsafePointer<Swift.UInt8>?, _ {binding}Utf8Len: Swift.Int";

        /// <summary>The Swift <c>String</c> those two <c>@_cdecl</c> parameters carry.</summary>
        private static string Utf8StringCdeclArgument(string binding)
            => $"Swift.String(decoding: Swift.UnsafeBufferPointer(start: {binding}Utf8Ptr, count: {binding}Utf8Len), as: Swift.UTF8.self)";

        /// <summary>
        /// The C# side of a simple enum member's native call: the P/Invoke parameters (after the
        /// receiver), the call's arguments, and the UTF-8 buffers a <c>String</c> argument is pinned
        /// from (<see cref="WritePinnedNativeCall"/>).
        /// </summary>
        private sealed record SimpleEnumMemberArguments(
            List<string> PInvokeParams, List<string> CallArgs, List<(string Bytes, string Pointer, string Source)> Utf8Pins);

        private SimpleEnumMemberArguments PlanMemberArguments(IReadOnlyList<ArgumentDecl> paramDecls, EnumDecl enumDecl,
            ITypeDatabase typeDatabase, string csUnderlyingType, SyntheticNameScope scope)
        {
            var pinvokeParams = new List<string>();
            var callArgs = new List<string>();
            var pins = new List<(string, string, string)>();
            foreach (var param in paramDecls)
            {
                var argName = NameProvider.GetCSharpParameterName(param);
                if (IsSimpleEnumParam(param.SwiftTypeSpec, enumDecl))
                {
                    pinvokeParams.Add($"{csUnderlyingType} {argName}");
                    callArgs.Add(SimpleEnumCaseFloors.ToNative(CaseFloorGuardOf(enumDecl, typeDatabase), csUnderlyingType, argName));
                }
                else if (IsStringParam(param.SwiftTypeSpec))
                {
                    var bare = NameProvider.StripVerbatimPrefix(argName);
                    var bytes = scope.Mint($"__{bare}Utf8");
                    var pointer = scope.Mint($"__{bare}Utf8Ptr");
                    pins.Add((bytes, pointer, argName));
                    pinvokeParams.Add($"byte* {bare}Utf8Ptr");
                    pinvokeParams.Add($"nint {bare}Utf8Len");
                    callArgs.Add(pointer);
                    callArgs.Add($"(nint){bytes}.Length");
                }
                else
                {
                    var pinvokeType = GetSimpleParamType(param.SwiftTypeSpec, typeDatabase)!;
                    var marshalPrefix = MarshallingHelpers.IsBoolType(pinvokeType) ? MarshallingHelpers.BoolPInvokeParamAttribute + " " : "";
                    pinvokeParams.Add($"{marshalPrefix}{pinvokeType} {argName}");
                    callArgs.Add(argName);
                }
            }
            return new SimpleEnumMemberArguments(pinvokeParams, callArgs, pins);
        }

        private static string UnsafeIfPinned(SimpleEnumMemberArguments args) => args.Utf8Pins.Count > 0 ? "unsafe " : "";

        /// <summary>
        /// Writes the call of a member whose result is void, the enum itself, or a plain scalar. A
        /// throwing member's call carries its error slot already (<see cref="SimpleEnumErrorChannel.CallArgument"/>);
        /// its result is held until the slot has been checked, so a thrown error raises before the
        /// wrapper's sentinel can be returned as a value.
        /// </summary>
        /// <summary>
        /// The statement a mutating member writes its receiver back with once the native call returns
        /// (before a thrown error is raised: Swift keeps a mutation made before the throw), and the
        /// local that holds the call's result meanwhile.
        /// </summary>
        private sealed record ReceiverWriteBack(string Statement, string ResultLocal);

        private static void WriteNativeCallReturn(CSharpWriter csWriter, bool returnsVoid, bool returnsEnum, string enumName, string call,
            SimpleEnumErrorChannel? errorChannel = null, ReceiverWriteBack? writeBack = null)
        {
            if (writeBack is not null)
            {
                if (returnsVoid)
                {
                    csWriter.WriteLine($"{call};");
                    csWriter.WriteLine(writeBack.Statement);
                    errorChannel?.WriteCheck(csWriter);
                    return;
                }
                csWriter.WriteLine($"var {writeBack.ResultLocal} = {call};");
                csWriter.WriteLine(writeBack.Statement);
                errorChannel?.WriteCheck(csWriter);
                csWriter.WriteLine(returnsEnum
                    ? $"return ({enumName}){writeBack.ResultLocal};"
                    : $"return {writeBack.ResultLocal};");
                return;
            }
            if (errorChannel is not null)
            {
                if (returnsVoid)
                {
                    csWriter.WriteLine($"{call};");
                    errorChannel.WriteCheck(csWriter);
                    return;
                }
                csWriter.WriteLine($"var {errorChannel.ResultLocal} = {call};");
                errorChannel.WriteCheck(csWriter);
                csWriter.WriteLine(returnsEnum
                    ? $"return ({enumName}){errorChannel.ResultLocal};"
                    : $"return {errorChannel.ResultLocal};");
                return;
            }
            if (returnsVoid)
                csWriter.WriteLine($"{call};");
            else if (returnsEnum)
                csWriter.WriteLine($"return ({enumName}){call};");
            else
                csWriter.WriteLine($"return {call};");
        }

        /// <summary>
        /// The managed half of a throwing member's error channel, the one every synchronous throwing
        /// <c>@_cdecl</c> wrapper shares: the wrapper takes a trailing slot it clears on entry and fills
        /// with the retained error when the member throws, and the managed caller passes that slot,
        /// then raises a filled one through the module's error registry (a typed
        /// <c>SwiftException&lt;TError&gt;</c> carrying the payload) or, without one,
        /// <c>SwiftMarshal.ThrowSwiftError</c>.
        /// </summary>
        private sealed record SimpleEnumErrorChannel(string ErrorLocal, string ResultLocal, string Check)
        {
            /// <summary>The trailing P/Invoke argument the slot crosses as.</summary>
            public string CallArgument => $"out {ErrorLocal}";

            /// <summary>The trailing P/Invoke parameter the slot crosses as.</summary>
            public const string PInvokeParameter = "out IntPtr errorOut";

            public void WriteDeclaration(CSharpWriter csWriter) => csWriter.WriteLine($"IntPtr {ErrorLocal};");

            public void WriteCheck(CSharpWriter csWriter) => csWriter.WriteLine(Check);
        }

        /// <summary>
        /// Plans the error channel of a member that throws (null for one that does not), minting its
        /// locals in <paramref name="scope"/> so a parameter spelled like one keeps its name, and
        /// declares the error helpers the check calls in the extensions class, once.
        /// </summary>
        private SimpleEnumErrorChannel? PlanErrorChannel(bool throws, string moduleName, SyntheticNameScope scope)
        {
            if (!throws)
                return null;
            var errorLocal = scope.Mint("__error");
            var resultLocal = scope.Mint("__result");
            var registry = ErrorRegistryHelperEmitter.GetSyncDispatchHelperReference(moduleName, _simpleEnumEmissionContext);
            var check = registry != null
                ? $"if ({errorLocal} != IntPtr.Zero) throw {registry}.CreateSyncException({errorLocal}, SBW_GetErrorDescription({errorLocal}), SBW_ReleaseError);"
                : $"if ({errorLocal} != IntPtr.Zero) SwiftMarshal.ThrowSwiftError({errorLocal}, SBW_GetErrorDescription({errorLocal}), SBW_ReleaseError);";
            _pendingErrorHelperModule = moduleName;
            return new SimpleEnumErrorChannel(errorLocal, resultLocal, check);
        }

        /// <summary>
        /// Declares <c>SBW_GetErrorDescription</c> and <c>SBW_ReleaseError</c> in the extensions class
        /// after a throwing member's P/Invoke, once per class. The class frees string results through
        /// its own <c>PInvoke_SBW_Free</c>, so the shared helper's <c>SBW_Free</c> is not declared.
        /// </summary>
        private void EmitErrorHelperPInvokesIfNeeded(CSharpWriter csWriter)
        {
            if (_pendingErrorHelperModule is not { } moduleName)
                return;
            _pendingErrorHelperModule = null;
            var ctx = _simpleEnumEmissionContext ?? (_errorHelperFallbackContext ??= ModuleEmissionContext.CreateImplicitFallback());
            var typeKey = $"{moduleName}:{_simpleEnumExtensionsClassName}";
            Utf8SliceEmitter.MarkFreePInvokeEmittedForType(typeKey, ctx);
            ErrorDescriptionEmitter.EmitCSharpBaseErrorPInvokesIfNeeded(csWriter, typeKey, moduleName, _wrapperLibName, null, ctx);
        }

        private string? _pendingErrorHelperModule;

        // Dedups the helpers per handler when no module context was captured.
        private ModuleEmissionContext? _errorHelperFallbackContext;

        /// <summary>The Swift wrapper parameter a throwing member's error slot crosses as.</summary>
        private const string SwiftErrorOutParameter = "_ errorOut: Swift.UnsafeMutablePointer<Swift.UnsafeMutableRawPointer?>";

        /// <summary>
        /// Writes a wrapper body that calls its member, through <paramref name="writeBody"/> given the
        /// prefix the call takes (<c>try </c> for a throwing member). A throwing member's call runs in a
        /// <c>do</c>/<c>catch</c> that clears the error slot first, stores a thrown error retained in the
        /// slot, and returns <paramref name="sentinel"/> (none for a <c>Void</c> wrapper): the caller
        /// reads the slot before the result.
        /// </summary>
        private static void WriteSwiftMemberCall(SwiftWriter swiftWriter, bool throws, string? sentinel, Action<string> writeBody)
        {
            if (!throws)
            {
                writeBody("");
                return;
            }
            ThrowingWrapperErrorContractEmitter.EmitInitialization(swiftWriter);
            swiftWriter.WriteLine("do {");
            swiftWriter.Indent++;
            writeBody("try ");
            swiftWriter.Indent--;
            swiftWriter.WriteLine("} catch {");
            swiftWriter.Indent++;
            swiftWriter.WriteLine("errorOut.pointee = Swift.Unmanaged.passRetained(error as Swift.AnyObject).toOpaque()");
            if (sentinel != null)
                swiftWriter.WriteLine($"return {sentinel}");
            swiftWriter.Indent--;
            swiftWriter.WriteLine("}");
        }

        /// <summary>The value a throwing wrapper returning <paramref name="swiftReturnType"/> returns with an error.</summary>
        private static string? SwiftErrorSentinel(string swiftReturnType) => swiftReturnType switch
        {
            "Swift.Void" => null,
            "Swift.Bool" => "false",
            _ when swiftReturnType.StartsWith("Swift.UnsafeMutableRawPointer", StringComparison.Ordinal) => "nil",
            _ => "0",
        };

        /// <summary>
        /// Writes <paramref name="writeCall"/> (the statements that call the P/Invoke), inside an
        /// <c>unsafe</c> block that pins each <c>String</c> argument's UTF-8 bytes when there is one.
        /// </summary>
        private static void WritePinnedNativeCall(CSharpWriter csWriter, SimpleEnumMemberArguments args, Action writeCall)
        {
            if (args.Utf8Pins.Count == 0)
            {
                writeCall();
                return;
            }
            csWriter.WriteLine("unsafe");
            csWriter.WriteLine("{");
            csWriter.Indent++;
            foreach (var (bytes, _, source) in args.Utf8Pins)
                csWriter.WriteLine($"var {bytes} = global::System.Text.Encoding.UTF8.GetBytes({source});");
            foreach (var (bytes, pointer, _) in args.Utf8Pins)
                csWriter.WriteLine($"fixed (byte* {pointer} = {bytes})");
            csWriter.WriteLine("{");
            csWriter.Indent++;
            writeCall();
            csWriter.Indent--;
            csWriter.WriteLine("}");
            csWriter.Indent--;
            csWriter.WriteLine("}");
        }

        /// <summary>
        /// Emits the Swift wrapper for an instance property getter.
        /// </summary>
        private void EmitSimpleEnumPropertySwiftWrapper(SwiftWriter swiftWriter, EnumDecl enumDecl,
            PropertyDecl propertyDecl, string wrapperSymbol, string swiftScalarType,
            string moduleName, bool returnsEnum, bool returnsString, bool returnsOptionalString = false, bool throws = false)
        {
            var enumQualifiedName = enumDecl.SwiftTypeName.ModuleQualifiedName;
            string swiftReturnType;
            if (returnsOptionalString) swiftReturnType = "Swift.UnsafeMutableRawPointer?";
            // A throwing string result returns nil with the error.
            else if (returnsString) swiftReturnType = throws ? "Swift.UnsafeMutableRawPointer?" : "Swift.UnsafeMutableRawPointer";
            else if (returnsEnum) swiftReturnType = swiftScalarType;
            else swiftReturnType = GetSwiftPropertyReturnType(propertyDecl);
            if (throws)
                ErrorDescriptionEmitter.EmitIfNeeded(swiftWriter, moduleName, _simpleEnumEmissionContext);
            var errorOutParameter = throws ? SwiftErrorOutParameter : null;

            // Emit availability annotations from the enum, member, and ancestor chain.
            // @_cdecl wrappers are top-level functions and don't inherit enclosing type availability.
            var availability = WrapperEmitterHelpers.MergeAvailability(propertyDecl.AvailabilityAnnotations, enumDecl);
            WrapperEmitterHelpers.EmitSwiftAvailability(swiftWriter, availability);
            // The wrapper calls the member synchronously; a main-actor enum's members are isolated.
            WrapperEmitterHelpers.EmitMainActorIfNeeded(
                swiftWriter, enumDecl, propertyDecl.IsMainActorIsolated, propertyDecl.IsNonisolated);

            swiftWriter.WriteLine($"@_cdecl(\"{wrapperSymbol}\")");
            var parameters = errorOutParameter is null ? $"_ tag: {swiftScalarType}" : $"_ tag: {swiftScalarType}, {errorOutParameter}";
            swiftWriter.WriteLine($"public func _sbw_{GetSwiftWrapperIdentifierPath(enumDecl)}_get_{propertyDecl.Name}({parameters}) -> {swiftReturnType} {{");
            swiftWriter.Indent++;

            // Convert tag to enum value. Always use switch-based reconstruction
            // because C# enum values are sequential tags (ABI JSON lacks raw values).
            EmitTagToEnumSwitch(swiftWriter, enumDecl, enumQualifiedName, swiftScalarType);

            WriteSwiftGetterBody(swiftWriter, enumDecl, enumQualifiedName, swiftScalarType,
                $"{SwiftCaseLocal}.{NameProvider.EscapeSwiftKeyword(propertyDecl.Name)}", swiftReturnType,
                throws, returnsEnum, returnsString, returnsOptionalString);

            swiftWriter.Indent--;
            swiftWriter.WriteLine("}");
            swiftWriter.WriteLine();
        }

        /// <summary>
        /// Emits the Swift wrapper for a static property getter.
        /// </summary>
        private void EmitSimpleEnumStaticPropertySwiftWrapper(SwiftWriter swiftWriter, EnumDecl enumDecl,
            PropertyDecl propertyDecl, string wrapperSymbol, string swiftScalarType,
            string moduleName, bool returnsEnum, bool returnsString, bool returnsOptionalString = false, bool throws = false)
        {
            var enumQualifiedName = enumDecl.SwiftTypeName.ModuleQualifiedName;
            string swiftReturnType;
            if (returnsOptionalString) swiftReturnType = "Swift.UnsafeMutableRawPointer?";
            // A throwing string result returns nil with the error.
            else if (returnsString) swiftReturnType = throws ? "Swift.UnsafeMutableRawPointer?" : "Swift.UnsafeMutableRawPointer";
            else if (returnsEnum) swiftReturnType = swiftScalarType;
            else swiftReturnType = GetSwiftPropertyReturnType(propertyDecl);
            if (throws)
                ErrorDescriptionEmitter.EmitIfNeeded(swiftWriter, moduleName, _simpleEnumEmissionContext);
            var errorOutParameter = throws ? SwiftErrorOutParameter : null;

            // Emit availability annotations from the enum, member, and ancestor chain.
            // @_cdecl wrappers are top-level functions and don't inherit enclosing type availability.
            var availability = WrapperEmitterHelpers.MergeAvailability(propertyDecl.AvailabilityAnnotations, enumDecl);
            WrapperEmitterHelpers.EmitSwiftAvailability(swiftWriter, availability);
            // The wrapper calls the member synchronously; a main-actor enum's members are isolated.
            WrapperEmitterHelpers.EmitMainActorIfNeeded(
                swiftWriter, enumDecl, propertyDecl.IsMainActorIsolated, propertyDecl.IsNonisolated);

            swiftWriter.WriteLine($"@_cdecl(\"{wrapperSymbol}\")");
            swiftWriter.WriteLine($"public func _sbw_{GetSwiftWrapperIdentifierPath(enumDecl)}_get_{propertyDecl.Name}({errorOutParameter}) -> {swiftReturnType} {{");
            swiftWriter.Indent++;

            WriteSwiftGetterBody(swiftWriter, enumDecl, enumQualifiedName, swiftScalarType,
                $"{enumQualifiedName}.{NameProvider.EscapeSwiftKeyword(propertyDecl.Name)}", swiftReturnType,
                throws, returnsEnum, returnsString, returnsOptionalString);

            swiftWriter.Indent--;
            swiftWriter.WriteLine("}");
            swiftWriter.WriteLine();
        }

        /// <summary>
        /// Emits the Swift wrapper for a static method.
        /// </summary>
        private void EmitSimpleEnumStaticMethodSwiftWrapper(SwiftWriter swiftWriter, EnumDecl enumDecl,
            MethodDecl methodDecl, string wrapperSymbol, string swiftScalarType,
            string moduleName, bool returnsEnum, bool returnsString)
        {
            var enumQualifiedName = enumDecl.SwiftTypeName.ModuleQualifiedName;
            bool throws = methodDecl.Throws;
            // A throwing string result returns nil with the error.
            var returnTypeStr = returnsString ? (throws ? "Swift.UnsafeMutableRawPointer?" : "Swift.UnsafeMutableRawPointer")
                : (returnsEnum ? swiftScalarType : GetSwiftReturnType(methodDecl));

            // Build parameter list (no tag/self for static methods)
            var swiftParams = new List<string>();
            var paramDecls = methodDecl.CSSignature
                .Skip(1)
                .Where(a => a.Name != "self")
                .ToList();
            // Sibling bindings so a reserved-name escape also dodges a sibling user binding.
            // The call-value loop reuses the same set, keeping decl and call in sync.
            var siblings = CdeclParamMapper.CollectSiblingBindingNames(paramDecls);
            foreach (var param in paramDecls)
            {
                bool isEnumParam = IsSimpleEnumParam(param.SwiftTypeSpec, enumDecl);
                var swiftType = isEnumParam ? swiftScalarType : GetSwiftParamType(param.SwiftTypeSpec, moduleName);
                if (swiftType != null)
                {
                    var label = NameProvider.IsGeneratedArgName(param.Name) ? "_" : param.Name;
                    // Escape only the internal binding token (not the external label) when it
                    // collides with a synthetic injected into this wrapper OR a sibling user binding.
                    // The call value below escapes the same token identically, keeping the two in sync.
                    var rawLabel = !string.IsNullOrEmpty(param.PrivateName) ? param.PrivateName : param.Name;
                    var binding = NameProvider.EscapeReservedSwiftWrapperLabel(
                        rawLabel, CdeclParamMapper.ExcludeSelf(siblings, rawLabel));
                    swiftParams.Add(IsStringParam(param.SwiftTypeSpec)
                        ? Utf8StringCdeclParams(StripSwiftBackticks(binding))
                        : $"{label} {binding}: {swiftType}");
                }
            }
            if (throws)
            {
                swiftParams.Add(SwiftErrorOutParameter);
                ErrorDescriptionEmitter.EmitIfNeeded(swiftWriter, moduleName, _simpleEnumEmissionContext);
            }

            // Emit availability annotations from the enum, member, and ancestor chain.
            // @_cdecl wrappers are top-level functions and don't inherit enclosing type availability.
            var availability = WrapperEmitterHelpers.MergeAvailability(methodDecl.AvailabilityAnnotations, enumDecl);
            WrapperEmitterHelpers.EmitSwiftAvailability(swiftWriter, availability);
            // The wrapper calls the member synchronously; a main-actor enum's members are isolated.
            WrapperEmitterHelpers.EmitMainActorIfNeeded(
                swiftWriter, enumDecl, methodDecl.IsMainActorIsolated, methodDecl.IsNonisolated);

            swiftWriter.WriteLine($"@_cdecl(\"{wrapperSymbol}\")");
            swiftWriter.WriteLine($"public func _sbw_{GetSwiftWrapperIdentifierPath(enumDecl)}_{methodDecl.Name}({string.Join(", ", swiftParams)}) -> {returnTypeStr} {{");
            swiftWriter.Indent++;

            // Build method call with arguments
            var callArgs = new List<string>();
            foreach (var param in paramDecls)
            {
                bool isEnumParam = IsSimpleEnumParam(param.SwiftTypeSpec, enumDecl);
                var label = NameProvider.IsGeneratedArgName(param.Name) ? "" : $"{NameProvider.StripCSharpKeywordPrefix(param.Name)}: ";
                // Escape identically to the param-decl loop (same sibling set, self-excluded).
                var rawLabel = !string.IsNullOrEmpty(param.PrivateName) ? param.PrivateName : param.Name;
                var argExpr = NameProvider.EscapeReservedSwiftWrapperLabel(
                    rawLabel, CdeclParamMapper.ExcludeSelf(siblings, rawLabel));
                if (isEnumParam)
                    argExpr = EmitEnumParamConversion(enumDecl, enumQualifiedName, swiftScalarType, argExpr);
                else if (IsStringParam(param.SwiftTypeSpec))
                    argExpr = Utf8StringCdeclArgument(StripSwiftBackticks(argExpr));
                callArgs.Add($"{label}{argExpr}");
            }

            var callStr = $"{enumQualifiedName}.{NameProvider.ParserNameToSwift(methodDecl)}({string.Join(", ", callArgs)})";

            WriteSwiftMethodBody(swiftWriter, enumDecl, enumQualifiedName, swiftScalarType, callStr, returnTypeStr,
                throws, returnsEnum, returnsString);

            swiftWriter.Indent--;
            swiftWriter.WriteLine("}");
            swiftWriter.WriteLine();
        }

        /// <summary>
        /// Writes the body of a member wrapper after the receiver is in <c>value</c>: the call, and the
        /// result crossing back as a UTF-8 slice, the enum's scalar, or itself.
        /// </summary>
        private void WriteSwiftMethodBody(SwiftWriter swiftWriter, EnumDecl enumDecl, string enumQualifiedName,
            string swiftScalarType, string callStr, string returnTypeStr, bool throws, bool returnsEnum, bool returnsString)
            => WriteSwiftMemberCall(swiftWriter, throws, SwiftErrorSentinel(returnTypeStr), tryPrefix =>
            {
                if (returnsString)
                {
                    EmitStringReturnSwiftBody(swiftWriter, tryPrefix + callStr);
                }
                else if (returnsEnum)
                {
                    // Convert the returned enum back to the scalar the C# side will cast to the
                    // enum — GetCaseMarshalScalar, matching the emitted C# member value (real raw
                    // value for integral RawRepresentable enums, declaration-order tag otherwise).
                    swiftWriter.WriteLine($"let result = {tryPrefix}{callStr}");
                    EmitEnumToTagSwitch(swiftWriter, enumDecl, enumQualifiedName, "result", swiftScalarType);
                }
                else
                {
                    swiftWriter.WriteLine($"return {tryPrefix}{callStr}");
                }
            });

        /// <summary>
        /// Writes the body of a getter wrapper: the read of <paramref name="readExpr"/>, and the value
        /// crossing back as a UTF-8 slice (nil for an absent optional string), the enum's scalar, or
        /// itself.
        /// </summary>
        private void WriteSwiftGetterBody(SwiftWriter swiftWriter, EnumDecl enumDecl, string enumQualifiedName,
            string swiftScalarType, string readExpr, string swiftReturnType, bool throws, bool returnsEnum,
            bool returnsString, bool returnsOptionalString)
            => WriteSwiftMemberCall(swiftWriter, throws, SwiftErrorSentinel(swiftReturnType), tryPrefix =>
            {
                if (returnsOptionalString)
                {
                    EmitOptionalStringReturnSwiftBody(swiftWriter, tryPrefix + readExpr);
                }
                else if (returnsString)
                {
                    EmitStringReturnSwiftBody(swiftWriter, tryPrefix + readExpr);
                }
                else if (returnsEnum)
                {
                    swiftWriter.WriteLine($"let result = {tryPrefix}{readExpr}");
                    EmitEnumToTagSwitch(swiftWriter, enumDecl, enumQualifiedName, "result", swiftScalarType);
                }
                else
                {
                    swiftWriter.WriteLine($"return {tryPrefix}{readExpr}");
                }
            });

        /// <summary>
        /// Emits the Swift body for a string return: allocates SBW_Utf8Slice on heap, returns pointer.
        /// </summary>
        private static void EmitStringReturnSwiftBody(SwiftWriter swiftWriter, string expression)
        {
            swiftWriter.WriteLine($"let result: Swift.String = {expression}");
            swiftWriter.WriteLine("let utf8 = Swift.Array(result.utf8)");
            swiftWriter.WriteLine("let bufferPtr = Swift.UnsafeMutablePointer<Swift.UInt8>.allocate(capacity: Swift.max(utf8.count, 1))");
            swiftWriter.WriteLine("utf8.withUnsafeBufferPointer { src in");
            swiftWriter.Indent++;
            swiftWriter.WriteLine("if utf8.count > 0 { bufferPtr.initialize(from: src.baseAddress!, count: src.count) }");
            swiftWriter.Indent--;
            swiftWriter.WriteLine("}");
            swiftWriter.WriteLine("let slicePtr = Swift.UnsafeMutablePointer<SBW_Utf8Slice>.allocate(capacity: 1)");
            swiftWriter.WriteLine("slicePtr.initialize(to: SBW_Utf8Slice(ptr: bufferPtr, len: utf8.count))");
            swiftWriter.WriteLine("return Swift.UnsafeMutableRawPointer(slicePtr)");
        }

        /// <summary>
        /// Emits the Swift body for an Optional&lt;String&gt; return: nil → return nil; some → allocate Utf8Slice.
        /// Caller receives `UnsafeMutableRawPointer?`; C# side checks IntPtr.Zero for the None case.
        /// </summary>
        private static void EmitOptionalStringReturnSwiftBody(SwiftWriter swiftWriter, string expression)
        {
            swiftWriter.WriteLine($"guard let result: Swift.String = {expression} else {{ return nil }}");
            swiftWriter.WriteLine("let utf8 = Swift.Array(result.utf8)");
            swiftWriter.WriteLine("let bufferPtr = Swift.UnsafeMutablePointer<Swift.UInt8>.allocate(capacity: Swift.max(utf8.count, 1))");
            swiftWriter.WriteLine("utf8.withUnsafeBufferPointer { src in");
            swiftWriter.Indent++;
            swiftWriter.WriteLine("if utf8.count > 0 { bufferPtr.initialize(from: src.baseAddress!, count: src.count) }");
            swiftWriter.Indent--;
            swiftWriter.WriteLine("}");
            swiftWriter.WriteLine("let slicePtr = Swift.UnsafeMutablePointer<SBW_Utf8Slice>.allocate(capacity: 1)");
            swiftWriter.WriteLine("slicePtr.initialize(to: SBW_Utf8Slice(ptr: bufferPtr, len: utf8.count))");
            swiftWriter.WriteLine("return Swift.UnsafeMutableRawPointer(slicePtr)");
        }

        // Utf8Slice struct is now shared at module level (emitted by ModuleHandler).
        private string _wrapperLibName = "SwiftBindings";

        // EmissionContext captured at EmitSimpleEnumExtensions entry so the per-method
        // and per-property emit helpers can register their SBW_ wrapper symbols with
        // the wrapper-symbol contract without threading the context through every
        // signature.
        private ModuleEmissionContext? _simpleEnumEmissionContext;

        /// <summary>The extensions class the members of the enum being emitted are declared in.</summary>
        private string? _simpleEnumExtensionsClassName;

        /// <summary>
        /// Records an emitted extensions-class member in the API manifest, against the wrapper
        /// <paramref name="entrySymbol"/> it calls, and which Swift declaration it stands for. It is
        /// public surface like any other member, so a later generator that stops declaring it is a
        /// removal the manifest gate sees; and its name is shaped like every other member's (a
        /// case-only rename gives <c>Value</c> to a newly added <c>Value</c> and moves the old
        /// <c>value</c> to <c>Value2</c>), so the package merge compares it as well. Parameters are
        /// written as declared (<c>this Choice self</c>) and keyed by their types alone.
        /// </summary>
        private void RecordExtensionMember(BaseDecl declaration, string csharpName, IEnumerable<string>? parameters,
            string entrySymbol, ITypeDatabase typeDatabase)
        {
            if (_simpleEnumEmissionContext is null || _simpleEnumExtensionsClassName is null)
                return;
            var key = $"{_simpleEnumExtensionsClassName}.{csharpName}";
            if (parameters is not null)
                key += ModuleEmissionContext.FormatParameterPortion(parameters.Select(p => p[..p.LastIndexOf(' ')]));
            _simpleEnumEmissionContext.RecordApiManifestEntry(key, entrySymbol, declaration, typeDatabase);
        }

        private bool _freePInvokeEmittedInExtensions;

        /// <summary>
        /// Emits a C# string-returning extension method for an instance property using Utf8Slice marshalling.
        /// When <paramref name="isNullable"/> is true, the return type is `string?` and IntPtr.Zero from
        /// the Swift wrapper maps to null (used for Optional&lt;String&gt; returns like LocalizedError.errorDescription).
        /// </summary>
        private void EmitStringReturnExtensionMethod(CSharpWriter csWriter, string enumName,
            string propertyPascalName, string wrapperSymbol, string csUnderlyingType, string moduleName,
            bool isStatic, bool isNullable = false, bool mainActor = false,
            BaseDecl? availabilityMember = null, EnumDecl? enumDecl = null, string? caseFloorGuard = null,
            bool throws = false)
        {
            var freeSymbol = Utf8SliceEmitter.GetFreeSymbolName(moduleName);
            var selfParam = isStatic ? "" : $"this {enumName} self";
            var callArg = isStatic ? "" : SimpleEnumCaseFloors.ToNative(caseFloorGuard, csUnderlyingType, "self");
            var returnType = isNullable ? "string?" : "string";
            var errorChannel = PlanErrorChannel(throws, moduleName,
                new SyntheticNameScope(isStatic ? ["resultPtr", "slice"] : ["self", "resultPtr", "slice"]));
            if (errorChannel is not null)
                callArg = callArg.Length == 0 ? errorChannel.CallArgument : $"{callArg}, {errorChannel.CallArgument}";

            TypeAnnotationHelper.EmitMainActorMemberHeader(csWriter, mainActor);
            EmitMemberAvailabilityAttributes(csWriter, availabilityMember, enumDecl);
            csWriter.WriteLine($"public static unsafe {returnType} Get{propertyPascalName}({selfParam})");
            csWriter.WriteLine("{");
            csWriter.Indent++;
            TypeAnnotationHelper.EmitMainActorGuard(csWriter, mainActor);
            EmitMemberAvailabilityGuard(csWriter, availabilityMember, enumDecl, $"{enumName}.{propertyPascalName}");
            errorChannel?.WriteDeclaration(csWriter);
            csWriter.WriteLine($"IntPtr resultPtr = PInvoke_Get{propertyPascalName}({callArg});");
            // A thrown error comes back with no result to free.
            errorChannel?.WriteCheck(csWriter);
            if (isNullable)
                csWriter.WriteLine("if (resultPtr == IntPtr.Zero) return null;");
            csWriter.WriteLine("try");
            csWriter.WriteLine("{");
            csWriter.Indent++;
            csWriter.WriteLine("var slice = *(Utf8Slice*)resultPtr;");
            csWriter.WriteLine("return slice.Len > 0");
            csWriter.Indent++;
            csWriter.WriteLine("? global::System.Text.Encoding.UTF8.GetString((byte*)slice.Ptr, (int)slice.Len)");
            csWriter.WriteLine(": string.Empty;");
            csWriter.Indent--;
            csWriter.Indent--;
            csWriter.WriteLine("}");
            csWriter.WriteLine($"finally {{ PInvoke_SBW_Free(resultPtr); }}");
            csWriter.Indent--;
            csWriter.WriteLine("}");
            csWriter.WriteLine();

            // P/Invoke for getter
            var pinvokeParams = isStatic ? "" : $"{csUnderlyingType} tag";
            if (errorChannel is not null)
                pinvokeParams = pinvokeParams.Length == 0 ? SimpleEnumErrorChannel.PInvokeParameter : $"{pinvokeParams}, {SimpleEnumErrorChannel.PInvokeParameter}";
            csWriter.WriteLine($"[global::System.Runtime.InteropServices.LibraryImport(\"{_wrapperLibName}\", EntryPoint = \"{wrapperSymbol}\")]");
            csWriter.WriteLine($"private static partial IntPtr PInvoke_Get{propertyPascalName}({pinvokeParams});");
            csWriter.WriteLine();

            // P/Invoke for free
            EmitFreePInvokeIfNeeded(csWriter, moduleName);
        }

        /// <summary>
        /// Emits a C# string-returning static method using Utf8Slice marshalling.
        /// </summary>
        private void EmitStringReturnStaticMethod(CSharpWriter csWriter, string enumName,
            string methodPascalName, string wrapperSymbol, string csUnderlyingType, string moduleName,
            List<ArgumentDecl> paramDecls, EnumDecl enumDecl, ITypeDatabase typeDatabase, bool mainActor = false,
            BaseDecl? availabilityMember = null, bool throws = false)
        {
            var freeSymbol = Utf8SliceEmitter.GetFreeSymbolName(moduleName);

            // Build C# parameter list
            var csParams = new List<string>();
            var csParamNames = new List<string>();
            foreach (var param in paramDecls)
            {
                bool isEnumParam = IsSimpleEnumParam(param.SwiftTypeSpec, enumDecl);
                var paramType = isEnumParam ? enumName
                    : GetSimpleParamType(param.SwiftTypeSpec, typeDatabase)!;
                var csParamName = NameProvider.GetCSharpParameterName(param);
                csParamNames.Add(csParamName);
                csParams.Add($"{paramType} {csParamName}");
            }

            // The body's scratch locals share a scope with those parameters, so they are minted
            // against them: a parameter spelled like one keeps its name and the local moves.
            var bodyScope = new SyntheticNameScope(csParamNames);
            var resultPtrName = bodyScope.Mint("resultPtr");
            var sliceName = bodyScope.Mint("slice");
            var memberArgs = PlanMemberArguments(paramDecls, enumDecl, typeDatabase, csUnderlyingType, bodyScope);
            var errorChannel = PlanErrorChannel(throws, moduleName, bodyScope);
            var callArgs = new List<string>(memberArgs.CallArgs);
            if (errorChannel is not null)
                callArgs.Add(errorChannel.CallArgument);

            TypeAnnotationHelper.EmitMainActorMemberHeader(csWriter, mainActor);
            EmitMemberAvailabilityAttributes(csWriter, availabilityMember, enumDecl);
            csWriter.WriteLine($"public static unsafe string {methodPascalName}({string.Join(", ", csParams)})");
            csWriter.WriteLine("{");
            csWriter.Indent++;
            TypeAnnotationHelper.EmitMainActorGuard(csWriter, mainActor);
            EmitMemberAvailabilityGuard(csWriter, availabilityMember, enumDecl, $"{enumName}.{methodPascalName}");

            // Build call args
            csWriter.WriteLine($"IntPtr {resultPtrName};");
            errorChannel?.WriteDeclaration(csWriter);
            WritePinnedNativeCall(csWriter, memberArgs,
                () => csWriter.WriteLine($"{resultPtrName} = PInvoke_{methodPascalName}({string.Join(", ", callArgs)});"));
            // A thrown error comes back with no result to free.
            errorChannel?.WriteCheck(csWriter);
            csWriter.WriteLine("try");
            csWriter.WriteLine("{");
            csWriter.Indent++;
            csWriter.WriteLine($"var {sliceName} = *(Utf8Slice*){resultPtrName};");
            csWriter.WriteLine($"return {sliceName}.Len > 0");
            csWriter.Indent++;
            csWriter.WriteLine($"? global::System.Text.Encoding.UTF8.GetString((byte*){sliceName}.Ptr, (int){sliceName}.Len)");
            csWriter.WriteLine(": string.Empty;");
            csWriter.Indent--;
            csWriter.Indent--;
            csWriter.WriteLine("}");
            csWriter.WriteLine($"finally {{ PInvoke_SBW_Free({resultPtrName}); }}");
            csWriter.Indent--;
            csWriter.WriteLine("}");
            csWriter.WriteLine();

            // P/Invoke for method
            var pinvokeParams = new List<string>(memberArgs.PInvokeParams);
            if (errorChannel is not null)
                pinvokeParams.Add(SimpleEnumErrorChannel.PInvokeParameter);
            csWriter.WriteLine($"[global::System.Runtime.InteropServices.LibraryImport(\"{_wrapperLibName}\", EntryPoint = \"{wrapperSymbol}\")]");
            csWriter.WriteLine($"private static {UnsafeIfPinned(memberArgs)}partial IntPtr PInvoke_{methodPascalName}({PInvokeEmitHelper.DeduplicateCSharpParamNames(string.Join(", ", pinvokeParams))});");
            csWriter.WriteLine();

            EmitFreePInvokeIfNeeded(csWriter, moduleName);
        }

        /// <summary>
        /// Emits a C# string-returning static property accessor using Utf8Slice marshalling.
        /// When <paramref name="isNullable"/> is true, the return type is `string?` and IntPtr.Zero
        /// from the Swift wrapper maps to null.
        /// </summary>
        private void EmitStringReturnStaticPropertyAccessor(CSharpWriter csWriter, string enumName,
            string propertyPascalName, string wrapperSymbol, string moduleName, bool isNullable = false,
            bool mainActor = false, BaseDecl? availabilityMember = null, EnumDecl? enumDecl = null, bool throws = false)
        {
            var returnType = isNullable ? "string?" : "string";
            var errorChannel = PlanErrorChannel(throws, moduleName, new SyntheticNameScope(["resultPtr", "slice"]));
            TypeAnnotationHelper.EmitMainActorMemberHeader(csWriter, mainActor);
            EmitMemberAvailabilityAttributes(csWriter, availabilityMember, enumDecl);
            csWriter.WriteLine($"public static unsafe {returnType} {propertyPascalName}");
            csWriter.WriteLine("{");
            csWriter.Indent++;
            csWriter.WriteLine("get");
            csWriter.WriteLine("{");
            csWriter.Indent++;
            TypeAnnotationHelper.EmitMainActorGuard(csWriter, mainActor);
            EmitMemberAvailabilityGuard(csWriter, availabilityMember, enumDecl, $"{enumName}.{propertyPascalName}");
            errorChannel?.WriteDeclaration(csWriter);
            csWriter.WriteLine($"IntPtr resultPtr = PInvoke_Get{propertyPascalName}({errorChannel?.CallArgument});");
            // A thrown error comes back with no result to free.
            errorChannel?.WriteCheck(csWriter);
            if (isNullable)
                csWriter.WriteLine("if (resultPtr == IntPtr.Zero) return null;");
            csWriter.WriteLine("try");
            csWriter.WriteLine("{");
            csWriter.Indent++;
            csWriter.WriteLine("var slice = *(Utf8Slice*)resultPtr;");
            csWriter.WriteLine("return slice.Len > 0");
            csWriter.Indent++;
            csWriter.WriteLine("? global::System.Text.Encoding.UTF8.GetString((byte*)slice.Ptr, (int)slice.Len)");
            csWriter.WriteLine(": string.Empty;");
            csWriter.Indent--;
            csWriter.Indent--;
            csWriter.WriteLine("}");
            csWriter.WriteLine($"finally {{ PInvoke_SBW_Free(resultPtr); }}");
            csWriter.Indent--;
            csWriter.WriteLine("}");
            csWriter.Indent--;
            csWriter.WriteLine("}");
            csWriter.WriteLine();

            csWriter.WriteLine($"[global::System.Runtime.InteropServices.LibraryImport(\"{_wrapperLibName}\", EntryPoint = \"{wrapperSymbol}\")]");
            csWriter.WriteLine($"private static partial IntPtr PInvoke_Get{propertyPascalName}({(errorChannel is null ? "" : SimpleEnumErrorChannel.PInvokeParameter)});");
            csWriter.WriteLine();

            EmitFreePInvokeIfNeeded(csWriter, moduleName);
        }

        /// <summary>
        /// Emits the SBW_Free P/Invoke once per extensions class.
        /// </summary>
        // An extension member's floor is its own merged with its enum's (declared in Swift, or
        // inferred from the OS symbol inventory): the extensions class is a sibling of the enum and
        // carries none of the enum's attributes, so the member advertises the merged floor itself and
        // refuses a below-floor call before its wrapper reaches a symbol the OS may lack, as a member
        // of any other floored type does.
        private static IReadOnlyList<AvailabilityAnnotation>? MemberFloor(BaseDecl? member, EnumDecl? enumDecl) =>
            member is null ? null : AvailabilityHelpers.MergeAvailabilityFromAncestors(member.AvailabilityAnnotations, enumDecl);

        private static void EmitMemberAvailabilityAttributes(CSharpWriter csWriter, BaseDecl? member, EnumDecl? enumDecl) =>
            AvailabilityAttributeEmitter.EmitAvailabilityAttributes(csWriter, MemberFloor(member, enumDecl), parentDecl: null, emitObsolete: false);

        private static bool NeedsMemberAvailabilityGuard(BaseDecl? member, EnumDecl? enumDecl) =>
            AvailabilityAttributeEmitter.BuildIsAvailableCondition(MemberFloor(member, enumDecl)) is not null;

        private static void EmitMemberAvailabilityGuard(CSharpWriter csWriter, BaseDecl? member, EnumDecl? enumDecl, string description)
        {
            if (NeedsMemberAvailabilityGuard(member, enumDecl))
                AvailabilityAttributeEmitter.EmitRuntimeAvailabilityGuard(csWriter, MemberFloor(member, enumDecl), description);
        }

        private void EmitFreePInvokeIfNeeded(CSharpWriter csWriter, string moduleName)
        {
            if (_freePInvokeEmittedInExtensions) return;
            _freePInvokeEmittedInExtensions = true;
            var freeSymbol = Utf8SliceEmitter.GetFreeSymbolName(moduleName);
            csWriter.WriteLine($"[global::System.Runtime.InteropServices.LibraryImport(\"{_wrapperLibName}\", EntryPoint = \"{freeSymbol}\")]");
            csWriter.WriteLine("private static partial void PInvoke_SBW_Free(IntPtr ptr);");
            csWriter.WriteLine();
        }

        /// <summary>
        /// Gets the Swift return type string for a property.
        /// </summary>
        private static string GetSwiftPropertyReturnType(PropertyDecl propertyDecl)
        {
            var typeSpec = propertyDecl.SwiftTypeSpec;
            if (typeSpec is NamedTypeSpec named)
            {
                if (named.Name == "Swift.String") return "Swift.String";
                if (named.Name == "Swift.Bool") return "Swift.Bool";
                if (named.Name == "Swift.Int") return "Swift.Int";
                if (named.Name == "Swift.Int32") return "Swift.Int32";
                if (named.Name == "Swift.Double") return "Swift.Double";
                if (named.Name == "Swift.Float") return "Swift.Float";
                return named.NameWithoutModule;
            }
            return "Swift.Void";
        }

        // === Helper Methods for Simple Enum Emission ===

        private static bool IsSimpleEnumReturn(TypeSpec? typeSpec, EnumDecl enumDecl, ITypeDatabase typeDatabase)
        {
            if (typeSpec is NamedTypeSpec namedType)
            {
                var typeName = namedType.NameWithoutModule;
                return typeName == SwiftDeclSpelling.SwiftSpelledName(enumDecl);
            }
            return false;
        }

        private static bool IsVoidReturn(TypeSpec typeSpec)
        {
            if (typeSpec is TupleTypeSpec tuple && tuple.Elements.Count == 0)
                return true;
            if (typeSpec is NamedTypeSpec named && named.Name == "Swift.Void")
                return true;
            return false;
        }

        /// <summary>
        /// Gets C# return type for a non-void, non-enum return.
        /// Returns null if the type is unsupported.
        /// </summary>
        private static string? GetSimpleReturnType(TypeSpec typeSpec, ITypeDatabase typeDatabase)
        {
            if (typeSpec is NamedTypeSpec named)
            {
                // Check for primitive types
                var primitiveType = MapSwiftPrimitive(named.Name);
                if (primitiveType != null) return primitiveType;

                // Check if SwiftString
                if (named.Name == "Swift.String") return "string";
                if (named.Name == "Swift.Bool") return "bool";
            }
            return null;
        }

        /// <summary>
        /// Gets C# parameter type for a simple enum method parameter.
        /// Returns null if the type is unsupported.
        /// </summary>
        private static string? GetSimpleParamType(TypeSpec typeSpec, ITypeDatabase typeDatabase)
        {
            if (typeSpec is NamedTypeSpec named)
            {
                var primitiveType = MapSwiftPrimitive(named.Name);
                if (primitiveType != null) return primitiveType;

                if (named.Name == "Swift.String") return "string";
                if (named.Name == "Swift.Bool") return "bool";
            }
            return null;
        }

        /// <summary>
        /// Gets the Swift return type string for a method.
        /// </summary>
        private static string GetSwiftReturnType(MethodDecl methodDecl)
        {
            var returnTypeSpec = methodDecl.CSSignature.FirstOrDefault()?.SwiftTypeSpec;
            if (returnTypeSpec == null) return "Swift.Void";

            if (returnTypeSpec is TupleTypeSpec tuple && tuple.Elements.Count == 0)
                return "Swift.Void";

            if (returnTypeSpec is NamedTypeSpec named)
            {
                if (named.Name == "Swift.String") return "Swift.String";
                if (named.Name == "Swift.Bool") return "Swift.Bool";
                if (named.Name == "Swift.Int") return "Swift.Int";
                if (named.Name == "Swift.Int32") return "Swift.Int32";
                if (named.Name == "Swift.Double") return "Swift.Double";
                if (named.Name == "Swift.Float") return "Swift.Float";
                return named.NameWithoutModule;
            }

            return "Swift.Void";
        }

        /// <summary>
        /// Gets the Swift parameter type string.
        /// </summary>
        private static string? GetSwiftParamType(TypeSpec typeSpec, string moduleName)
        {
            if (typeSpec is NamedTypeSpec named)
            {
                var name = named.Name;
                // Stdlib names keep their module: a member of the bound enum can capture the bare spelling.
                if (name.StartsWith("Swift.")) return name;
                if (name.StartsWith(moduleName + ".")) return named.NameWithoutModule;
                return named.NameWithoutModule;
            }
            return null;
        }

        private static string? MapSwiftPrimitive(string swiftName)
        {
            return swiftName switch
            {
                "Swift.Int" => "nint",
                "Swift.UInt" => "nuint",
                "Swift.Int8" => "sbyte",
                "Swift.UInt8" => "byte",
                "Swift.Int16" => "short",
                "Swift.UInt16" => "ushort",
                "Swift.Int32" => "int",
                "Swift.UInt32" => "uint",
                "Swift.Int64" => "long",
                "Swift.UInt64" => "ulong",
                "Swift.Float" => "float",
                "Swift.Double" => "double",
                _ => null
            };
        }

        private static string GetSwiftRawValueCast(EnumDecl enumDecl, string swiftScalarType)
        {
            // For Int raw values, need to cast the scalar type to the raw value type
            var rawType = enumDecl.RawValueTypeName!;
            if (rawType == swiftScalarType || rawType == "Int32" && swiftScalarType == "Int32")
                return "tag";
            return $"{rawType}(tag)";
        }

        /// <summary>
        /// Generates a Swift expression to convert a scalar parameter to an enum value.
        /// For RawRepresentable enums, uses the rawValue initializer.
        /// For non-RawRepresentable enums, uses a direct case mapping expression.
        /// </summary>
        private static string EmitEnumParamConversion(EnumDecl enumDecl, string enumQualifiedName,
            string swiftScalarType, string paramExpr)
        {
            // Reconstruct the enum from the incoming scalar via a switch keyed on
            // GetCaseMarshalScalar — the SAME value the C# side passed (the cast enum member),
            // i.e. the real Swift raw value for integral RawRepresentable enums and the
            // declaration-order tag otherwise. Generate an inline closure with the switch.
            // A case floored above the enum is named only under `#available`, as in
            // EmitTagToEnumSwitch: naming it bare does not compile below its floor. The managed side
            // refuses it there first (SimpleEnumCaseFloors), so the else arm is never reached.
            // An enum crossing by case identity maps through its shared helpers instead.
            if (SimpleEnumCrossing.GetCaseMap(enumDecl) is { Cases: not null } caseMap)
                return SimpleEnumCrossing.ScalarToCaseOrTrap(caseMap, enumQualifiedName, paramExpr);
            return $"{{ () -> {enumQualifiedName} in\n" +
                   $"    switch {paramExpr} {{\n" +
                   string.Join("\n", enumDecl.Cases.Select(c => EnumParamConversionArm(enumDecl, c))) +
                   $"\n    default: Swift.fatalError(\"[SwiftBindings] Invalid enum tag\")\n" +
                   $"    }}\n" +
                   $"}}()";
        }

        private static string EnumParamConversionArm(EnumDecl enumDecl, EnumCaseDecl caseDecl)
        {
            var tag = enumDecl.GetCaseMarshalScalar(caseDecl);
            if (!caseDecl.IsNameable)
                return $"    case {tag}: Swift.fatalError(\"[SwiftBindings] Case at index \\({tag}) {UnnameableCaseNote(caseDecl)}\")";
            var caseName = NameProvider.EscapeSwiftKeyword(caseDecl.Name);
            var caseAvailability = GetTighterCaseAvailability(caseDecl, enumDecl);
            if (caseAvailability.Count == 0)
                return $"    case {tag}: return .{caseName}";
            return $"    case {tag}: if #available({BuildIfAvailableClause(caseAvailability)}) {{ return .{caseName} }} " +
                   $"else {{ Swift.fatalError(\"[SwiftBindings] Case {caseDecl.Name} requires a newer OS version\") }}";
        }

        private static string DeterministicHash8(string input) => EmitterUtility.DeterministicHash8(input);

        /// <summary>
        /// Checks whether an enum can be safely emitted as a C# enum value type.
        /// Checks structural constraints only (nested types, non-equality operators).
        /// Members with compatible signatures are emitted as extensions; incompatible
        /// members are skipped with ReportCollector tracking — they don't block the gate.
        /// </summary>
        // Maps synthesized property names to the protocol conformance that generates them.
        // Only filtered when the enum actually conforms to the relevant protocol.
        private static readonly Dictionary<string, string> SynthesizedPropertyProtocols = new(StringComparer.Ordinal)
        {
            ["hashValue"]      = "Hashable",
            ["rawValue"]       = "RawRepresentable",
            ["allCases"]       = "CaseIterable",
            ["stringValue"]    = "CodingKey",
            ["intValue"]       = "CodingKey",
            ["_nsErrorDomain"] = "_ObjectiveCBridgeableError",
        };

        private static bool IsSynthesizedProperty(PropertyDecl prop, EnumDecl enumDecl)
        {
            if (!SynthesizedPropertyProtocols.TryGetValue(prop.Name, out var requiredProtocol))
                return false;
            // Note: a user-defined allCases on a CaseIterable enum can't be distinguished from
            // the synthesized one via ABI JSON alone. This is safe because allCases returns
            // [Self] (Array<EnumType>) which isn't emittable on the class path either — simple
            // enum types don't conform to ISwiftObject, so Array projection would fail.
            return enumDecl.Conformances.Any(c => c.Protocol.Name == requiredProtocol);
        }

        private static bool IsSynthesizedMethod(MethodDecl method, EnumDecl enumDecl)
            => MemberEmissionValidator.IsSynthesizedProtocolMethod(method, enumDecl);

        internal static bool CanSafelyEmitAsSimpleEnum(EnumDecl enumDecl)
        {
            // C# enums cannot contain nested types — if the enum has nested types,
            // they must be emitted inside the parent container (class-based path)
            if (enumDecl.Types.Any())
                return false;

            // Allow equality and comparison operators — C# integral enums support these natively.
            // Other operators (e.g., custom |, &, +) force the class-based path.
            if (enumDecl.Operators.Any(o => o.Name is not ("==" or "!=" or "<" or ">" or "<=" or ">=")))
                return false;

            // Properties, static methods, and instance methods with incompatible signatures
            // are handled by the extension emission path — compatible members are emitted,
            // incompatible members are skipped with ReportCollector tracking. They no longer
            // force the entire enum to the heavyweight class path.

            return true;
        }

        /// <summary>
        /// Checks whether all instance methods on an enum have signatures compatible with the
        /// simple-enum extension method emitter. Only methods whose return types and parameter
        /// types are within the supported primitive/string/bool/void/same-enum set qualify.
        /// If any instance method has an unsupported signature, the enum should stay class-based
        /// to avoid silently dropping members that the class path would have emitted.
        /// Module-internal methods (@usableFromInline internal) are excluded — they appear in
        /// ABI JSON but cannot be called from external Swift wrappers, so they must not block
        /// the simple path or be emitted as extension methods.
        /// </summary>
        internal static bool AreAllInstanceMethodsSimpleEmitterCompatible(EnumDecl enumDecl)
        {
            var instanceMethods = enumDecl.Methods
                .Where(m => !m.IsConstructor && m.MethodType != MethodType.Static)
                .Where(m => !IsSynthesizedMethod(m, enumDecl))
                .Where(m => !m.IsModuleInternal);

            foreach (var method in instanceMethods)
            {
                // Check return type
                var returnTypeSpec = method.CSSignature.FirstOrDefault()?.SwiftTypeSpec;
                if (returnTypeSpec != null && !IsVoidReturn(returnTypeSpec))
                {
                    bool returnsEnum = returnTypeSpec is NamedTypeSpec namedReturn &&
                        namedReturn.NameWithoutModule == SwiftDeclSpelling.SwiftSpelledName(enumDecl);
                    if (!returnsEnum && GetSimpleReturnType(returnTypeSpec, null!) == null)
                        return false;
                }

                // Check parameters (skip index 0 = return type, skip self)
                var paramDecls = method.CSSignature
                    .Skip(1)
                    .Where(a => a.Name != "self");

                foreach (var param in paramDecls)
                {
                    if (GetSimpleParamType(param.SwiftTypeSpec, null!) == null)
                        return false;
                }
            }

            return true;
        }
    }
}
