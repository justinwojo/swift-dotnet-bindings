// Copyright (c) Microsoft Corporation.
// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System.CodeDom.Compiler;
using Microsoft.Extensions.Logging;
using Swift.Runtime;

namespace BindingsGeneration
{
    /// <summary>
    /// Factory class for creating instances of FrozenStructHandler.
    /// </summary>
    public class FrozenStructHandlerFactory : HandlerFactory, IFactory<BaseDecl, ITypeHandler>
    {

        /// <summary>
        /// Initializes a new instance of the <see cref="FrozenStructHandlerFactory"/> class.
        /// </summary>
        /// <param name="loggerFactory">The logger factory instance.</param>
        public FrozenStructHandlerFactory(ILoggerFactory loggerFactory) : base(loggerFactory.CreateLogger<FrozenStructHandler>())
        {
        }

        /// <summary>
        /// Determines if the factory handles the specified declaration.
        /// </summary>
        /// <param name="decl">The base declaration.</param>
        public bool Handles(BaseDecl decl)
        {
            return decl is StructDecl structDecl && structDecl.IsFrozen;
        }

        /// <summary>
        /// Constructs a new instance of StructHandler.
        /// </summary>
        public ITypeHandler Construct()
        {
            return new FrozenStructHandler(_handlerLogger);
        }
    }

    /// <summary>
    /// Handler class for frozen struct declarations.
    /// </summary>
    public class FrozenStructHandler : BaseHandler, ITypeHandler
    {
        /// <summary>
        /// Initializes a new instance of the <see cref="FrozenStructHandler"/> class.
        /// </summary>
        /// <param name="logger">The logger instance.</param>
        /// <remarks>
        public FrozenStructHandler(ILogger logger) : base(logger)
        {
        }

        /// <inheritdoc/>
        public IEnvironment Marshal(BaseDecl baseDecl, ITypeDatabase typeDatabase)
        {
            if (baseDecl is not StructDecl structDecl)
            {
                throw new ArgumentException("The provided decl must be a StructDecl.", nameof(baseDecl));
            }
            return new TypeEnvironment(structDecl, typeDatabase);
        }

        /// <inheritdoc/>
        public void Emit(CSharpWriter csWriter, SwiftWriter swiftWriter, IEnvironment env, Conductor conductor, TypeHandlerContext context)
        {
            var structEnv = (TypeEnvironment)env;
            var structDecl = (StructDecl)structEnv.TypeDecl;
            var parentDecl = structDecl.ParentDecl ?? throw new ArgumentNullException(nameof(structDecl.ParentDecl));
            var moduleDecl = structDecl.ModuleDecl ?? throw new ArgumentNullException(nameof(structDecl.ModuleDecl));

            // Type-level skip conditions — evaluated via the shared list so this decision
            // can never drift from TypeSkipPrePass / SilentTombstoneRegistrar. Must happen
            // BEFORE RecordTypeEmitted: ReportCollector suppresses RecordTypeSkipped if the
            // type key is already in EmittedTypeKeys, so a skipped frozen struct would
            // otherwise be silently miscounted as emitted. The returned P/Invoke helper
            // context (pre-flattened conformances for generic types, to avoid CS7042) is
            // reused below when the type emits.
            var skipMatch = TypeSkipConditions.FirstMatch(structDecl, env.TypeDatabase, out var ownPInvokeContext);
            if (skipMatch is not null)
            {
                TypeSkipConditions.EmitHandlerTypeSkip(csWriter, structDecl, skipMatch, _logger);
                return;
            }

            ReportCollector.RecordTypeEmitted(structDecl);

            // Cross-module extension: frozen struct defined in module A, extended in module B.
            // Emit as a static extension class instead of a duplicate partial struct.
            // Mirrors ClassHandler.cs dispatch around RecordTypeEmitted — the parser only
            // surfaces foreign struct receivers when they carry extension members from the
            // current module (SwiftABIParser.HandleTypeDecl), so cross-module dispatch can
            // happen unconditionally for the module-mismatch shape.
            // Top-level cross-module receivers only. Nested types whose parent is a
            // cross-module-extension TypeDecl (e.g. structs declared inside
            // `extension ForeignModule.ForeignType { ... }`) are owned by the current
            // module and must emit normally so their members surface — re-routing them
            // through the cross-module path would skip on missing TypeDatabase entries.
            if (!string.IsNullOrEmpty(structDecl.SwiftTypeName.Module) &&
                structDecl.SwiftTypeName.Module != moduleDecl.Name &&
                structDecl.ParentDecl is ModuleDecl)
            {
                CrossModuleExtensionEmitter.Emit(
                    csWriter, swiftWriter, structDecl, moduleDecl, conductor, env, _logger,
                    context: context,
                    recurseNestedTypes: (decls, ctx) =>
                        base.HandleBaseDecl(csWriter, swiftWriter, decls, conductor, env.TypeDatabase, ctx));
                return;
            }

            // Retrieve type info from the type database
            var typeRecord = env.TypeDatabase.GetTypeRecordOrThrow(structDecl.SwiftTypeName);
            bool isProjectedAsClass = MarshallingHelpers.IsFrozenStructProjectedAsClass(typeRecord!);

            SwiftTypeInfo? swiftTypeInfo = typeRecord?.SwiftTypeInfo;

            // Get generic type parts if this is a generic type
            var typeNameWithGenerics = GenericTypeEmitter.GetTypeNameWithGenerics(structDecl, env.TypeDatabase);
            var whereClause = GenericTypeEmitter.GetWhereClause(structDecl, env.TypeDatabase);

            var ISwiftObjectMethodWriter = new ISwiftObjectMethodWriter(csWriter, env.TypeDatabase, moduleDecl, structDecl, typeNameWithGenerics, swiftWriter, context.GetEmissionContext());
            var pinvokeHelperContext = ownPInvokeContext ?? context.PInvokeHelperContext;

            // Compute property renames to resolve property/nested-type name collisions
            var propertyRenames = NameProvider.ComputePropertyRenames(structDecl, env.TypeDatabase);

            // Build child context for nested handlers
            var childContext = context with {
                PInvokeHelperContext = pinvokeHelperContext,
                PropertyRenames = propertyRenames
            };

            {
                var validatorEmissionCtx = context.GetEmissionContext();
                var extensionDefaultsIndex = validatorEmissionCtx?.ExtensionDefaultsIndex;
                var conformanceValidator = new ProtocolConformanceValidator(moduleDecl, env.TypeDatabase, extensionDefaultsIndex, validatorEmissionCtx);
                var interfaces = ProtocolConformanceHelper.GetImplementedInterfaces(
                    structDecl,
                    typeNameWithGenerics,
                    moduleDecl.Name,
                    env.TypeDatabase,
                    conformanceValidator);

                // Frozen structs projected as C# classes (ref fields) — mark with ISwiftStruct
                // so the SB1001 analyzer can distinguish them from Swift classes (Warning vs Info).
                if (isProjectedAsClass)
                    interfaces.Insert(1, nameof(ISwiftStruct));

                var (opaqueEmittable, opaqueSkipped) = MemberEmissionValidator.CountEmittableMembers(structDecl, env.TypeDatabase);
                var isOpaque = opaqueEmittable == 0 && opaqueSkipped > 0;
                if (isOpaque)
                    context.GetEmissionContext()?.AddEmittedOpaqueType(structDecl.SwiftTypeName.ModuleQualifiedName);
                TypeAnnotationHelper.EmitTypeDeclarationPreamble(
                    csWriter, structDecl, isOpaque ? opaqueSkipped : null, emitDisposalRemarks: isProjectedAsClass);
                if (isProjectedAsClass)
                {
                    var classDeclaration = $"public partial class {typeNameWithGenerics} : {string.Join(", ", interfaces)}";
                    if (!string.IsNullOrEmpty(whereClause))
                        classDeclaration += $" {whereClause}";
                    csWriter.WriteLine(classDeclaration);
                    csWriter.WriteLine("{");
                    csWriter.Indent++;

                    // Payload used for reference counting
                    csWriter.WriteLine("[global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]");
                    csWriter.WriteLine($"private SwiftSafeHandle<{typeNameWithGenerics}> _payload = SwiftSafeHandle<{typeNameWithGenerics}>.Zero;");
                    csWriter.WriteLine();
                    csWriter.WriteLine("[global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]");
                    csWriter.WriteLine($"public SwiftSafeHandle<{typeNameWithGenerics}> Payload => _payload;");
                    csWriter.WriteLine($"IntPtr ISwiftObject.SwiftHandle => _payload.DangerousGetHandle();");
                    csWriter.WriteLine(FinalizerSeamEmitter.SuppressPayloadFinalizerLine("_payload"));
                    csWriter.WriteLine();
                    // No wrapper finalizer: the _payload SwiftSafeHandle is itself a
                    // CriticalFinalizerObject whose own finalizer releases the Swift value
                    // (Cdecl VWT-destroy trampoline) — a separate ~T() would only re-do that
                    // release and make every instance a second finalizable object (two-cycle
                    // GC promotion). Matches the class-wrapper pattern (handle owns finalization).
                    // Borrowed (+0) marshals suppress the payload finalizer independently via
                    // ISwiftObject.SuppressPayloadFinalizer, so removing ~T() is ABI-neutral.
                    var disposeMethods = $$"""
                    /// <summary>Releases the underlying Swift object. Safe to call multiple times.</summary>
                    public void Dispose()
                    {
                        _payload.Dispose();
                        GC.SuppressFinalize(this);
                    }
                    """;
                    csWriter.WriteLines(disposeMethods);

                    // VWT Destroy via CallConvSwift is proven safe on both runtimes —
                    // no @_cdecl destroy wrapper needed.
                }

                if (swiftTypeInfo.HasValue && swiftTypeInfo.Value.MetadataPtr != IntPtr.Zero)
                {
                    unsafe
                    {
                        // Apply struct layout attributes
                        csWriter.WriteLine($"[global::System.Runtime.InteropServices.StructLayout(global::System.Runtime.InteropServices.LayoutKind.Sequential, Size = {swiftTypeInfo.Value.ValueWitnessTable->Size})]");
                    }
                }
                if (isProjectedAsClass)
                {
                    csWriter.WriteLine($"public struct Buffer {{");
                }
                else
                {
                    var structDeclaration = $"public unsafe partial struct {typeNameWithGenerics} : {string.Join(", ", interfaces)}";
                    if (!string.IsNullOrEmpty(whereClause))
                        structDeclaration += $" {whereClause}";
                    csWriter.WriteLine(structDeclaration);
                    csWriter.WriteLine("{");
                }
                csWriter.Indent++;

                csWriter.WriteLine(@"
                // For frozen structs, we need to emit fields that match the Swift struct's memory layout exactly.
                // These backing fields are required for proper memory layout and marshalling, even though they
                // are never directly accessed from C# code. The actual value access happens through Swift's
                // accessor methods.
                //
                // Important: Direct access to these fields from C# will not provide the correct value - always
                // use the generated property accessors which call into Swift.");

                // A Buffer whose fields Swift's layout is known for mirrors it member by member (the skip
                // conditions refused any it cannot); the rest keep the per-field emission below.
                var bufferPlan = isProjectedAsClass ? FrozenBufferLayout.TryPlan(structDecl, env.TypeDatabase) : null;
                if (bufferPlan is { Mismatch: { } mismatch })
                {
                    throw new InvalidOperationException(
                        $"Frozen struct '{structDecl.Name}' reached Buffer emission with a layout Swift does not share ({mismatch}); it should have been skipped.");
                }
                if (bufferPlan is not null)
                    EmitPlannedBufferFields(csWriter, bufferPlan);

                foreach (PropertyDecl propertyDecl in bufferPlan is null ? structDecl.Properties : Enumerable.Empty<PropertyDecl>())
                {
                    // A `static let`/`static var` has storage but lives in type-level metadata, not in the
                    // instance's value layout. Emitting it as a backing field over-sizes the Buffer mirror and
                    // shifts every following field, corrupting the blit. Only instance stored fields lay out here.
                    if (!propertyDecl.HasStorage || propertyDecl.IsStatic)
                        continue;

                    switch (ClassifyFrozenStructField(propertyDecl.SwiftTypeSpec, env.TypeDatabase, out int fieldByteSize, structDecl))
                    {
                        case FrozenFieldLayoutKind.IntPtrFields:
                            EmitIntPtrFields(csWriter, propertyDecl.Name, fieldByteSize);
                            break;
                        case FrozenFieldLayoutKind.Indeterminate:
                            // Unreachable in normal flow: a struct carrying an indeterminate-size stored
                            // field is skipped before emission (HasIndeterminateBufferLayout, a shared
                            // TypeSkipConditions entry). Guess-sizing the Buffer here would silently corrupt the
                            // heap, so assert the invariant loudly rather than emit a wrong-sized field.
                            throw new InvalidOperationException(
                                $"Frozen struct '{structDecl.Name}' stored field '{propertyDecl.Name}' has an " +
                                "indeterminate Buffer layout but reached field emission; it should have been skipped.");
                        default: // FrozenFieldLayoutKind.TypedField
                            var fieldRecord = env.TypeDatabase.GetTypeRecordOrThrow(propertyDecl.SwiftTypeSpec);
                            csWriter.WriteLine($"private {fieldRecord.CSharpTypeName.FullyQualifiedName} {propertyDecl.Name}_;  // Note: Do not access this field directly - use the property accessors");
                            break;
                    }
                }

                if (isProjectedAsClass)
                {
                    // Payload used for lowering at PInvoke boundary.
                    // Close ONLY the nested Buffer struct (opened above with a single Indent++);
                    // the enclosing class body stays open for the members emitted below. A prior
                    // `Indent -= 2` here popped both the Buffer and the class level while writing a
                    // single `}`, leaving the shared writer one indent short — every later member and
                    // top-level type drifted left, eventually landing at column 0.
                    csWriter.Indent--;
                    csWriter.WriteLine("}");
                    csWriter.WriteLine();
                    csWriter.WriteLine($"public unsafe PayloadBuffer<{typeNameWithGenerics}.Buffer> PayloadBuffer => new PayloadBuffer<{typeNameWithGenerics}.Buffer>(_payload);");
                    csWriter.WriteLine();
                }

                var emittedPropertyNames = new HashSet<string>();
                foreach (PropertyDecl propertyDecl in structDecl.Properties)
                {
                    // Attribute everything this property iteration writes to the PropertyDecl.
                    // `using` declarations so every `continue` path closes the scope without re-indent.
                    var propOwner = FragmentOwners.ForDecl(propertyDecl);
                    using var propCsScope = csWriter.BeginFragment(propOwner);
                    using var propSwiftScope = swiftWriter.BeginFragment(propOwner);
                    // Ahead of `emittedPropertyNames`, so a denied property does not claim a name it
                    // will never emit under and drop the sibling that projects to the same name.
                    if (EmissionSeam.TryDenyUpFront(propertyDecl, csWriter))
                        continue;

                    if (MemberEmissionValidator.IsSynthesizedProtocolProperty(propertyDecl, structDecl))
                    {
                        ReportCollector.RecordMemberSynthesized(propertyDecl);
                        continue;
                    }

                    var skipReason = MemberEmissionValidator.CanEmitProperty(propertyDecl, env.TypeDatabase, out var skipDetails, out _);
                    if (skipReason != null)
                    {
                        // The suffix goes to the report only: the `// Unsupported:` comment below
                        // carries the same string into generated source, which is a compared
                        // artifact, so enriching it there would move the emitted C#.
                        ReportCollector.RecordMemberSkipped(
                            propertyDecl, skipReason.Value,
                            (skipDetails ?? "") + UnresolvedAppleTypes.DescribeSuffix(
                                new[] { propertyDecl.SwiftTypeSpec }, env.TypeDatabase, propertyDecl.ModuleDecl?.Name));
                        // Mirror PropertyHandler's SkipProperty: leave a `// Unsupported:` tombstone
                        // so consumers can grep the file. The outer gate skips PropertyHandler.Emit
                        // entirely, so this is the only place the omission can be made visible.
                        UnsupportedCommentEmitter.EmitMemberSkipped(csWriter, propertyDecl.Name, BindingItemKind.Property, skipReason.Value, skipDetails, containingDecl: propertyDecl.ParentDecl);
                        continue;
                    }

                    // The first EMITTING claimant wins. Reserved only AFTER every skip decision
                    // above, and released again below when the emission does not happen: a property
                    // that never surfaces must not consume the C# name on its way out, or the
                    // sibling that projects to the same name is dropped as a duplicate and the type
                    // loses a member that has nothing wrong with it.
                    // Use post-rename name for consistency with the propertyNames collision set below.
                    var csPropertyName = NameProvider.GetFinalMemberName(
                        NameProvider.GetPropertyName(propertyDecl, structDecl), propertyRenames);
                    var propertyNameClaim = PropertyHandler.PropertyNameClaim(propertyDecl, csPropertyName);
                    if (!emittedPropertyNames.Add(propertyNameClaim))
                    {
                        _logger.LogInformation($"Skipping duplicate property '{structDecl.Name}.{csPropertyName}'.");
                        ReportCollector.RecordMemberSkipped(propertyDecl, SkipReason.DuplicateSignature, $"Property '{csPropertyName}' already emitted.");
                        continue;
                    }

                    if (conductor.TryGetPropertyHandler(propertyDecl, out var propertyHandler))
                    {
                        // Contain one frozen-struct property lowering. Escalates to the struct
                        // when the fault is not leaf-local.
                        EmissionSeam.Guard(
                            propertyDecl,
                            RecoveryScope.LeafApi,
                            structDecl,
                            () =>
                            {
                                var propertyEnv = propertyHandler.Marshal(propertyDecl, env.TypeDatabase);
                                propertyHandler.Emit(csWriter, swiftWriter, propertyEnv, conductor, childContext);
                            });
                    }
                    else
                    {
                        _logger.LogWarning($"No handler found for property {propertyDecl.Name}");
                    }

                    // The reservation above is a claim, not an outcome. PropertyHandler carries skip
                    // decisions the gates here cannot see (accessor signatures, closure storability,
                    // unresolved projections) and takes them by returning normally, and the seam can
                    // deny the property outright — either way nothing was written. Give the name back
                    // so a later sibling can claim it, rather than dropping it as a duplicate of a
                    // member the file does not contain.
                    if (!propertyDecl.WasEmitted)
                        emittedPropertyNames.Remove(propertyNameClaim);
                }
                csWriter.WriteLine();

                // Emit operators
                // For Equatable types with @_cdecl wrapper support, skip == and != operators
                // here so EqualityMethodsWriter emits them with CallConvCdecl instead of
                // CallConvSwift (which crashes on NativeAOT with non-blittable SafeHandle params).
                var operatorHandler = new OperatorHandler(_logger);
                var emittedOperatorSymbols = new HashSet<string>();
                var emittedOperators = new List<OperatorDecl>();
                bool hasEquatableConformance = structDecl.Conformances.Any(c => c.Protocol.Name == "Equatable");
                bool hasCdeclWrapperSupport = context.GetEmissionContext() != null &&
                    env.TypeDatabase.AsyncLibraryName != null &&
                    structDecl.GenericParameters.Count == 0;
                bool deferEqualityToWrapper = hasEquatableConformance && hasCdeclWrapperSupport;
                foreach (var operatorDecl in structDecl.Operators)
                {
                    if (OperatorHandler.IsSupportedOperator(operatorDecl.OperatorSymbol))
                    {
                        // Skip == and != when @_cdecl equality wrapper will handle them
                        if (deferEqualityToWrapper &&
                            (operatorDecl.OperatorSymbol == "==" || operatorDecl.OperatorSymbol == "!="))
                            continue;
                        // Contain one frozen-struct operator. Escalates to the struct so a
                        // recurring operator fault withdraws the type, not the free-function set.
                        bool emitted = false;
                        EmissionSeam.Guard(
                            operatorDecl,
                            RecoveryScope.LeafApi,
                            structDecl,
                            () => emitted = operatorHandler.EmitOperator(csWriter, operatorDecl, env.TypeDatabase, pinvokeHelperContext,
                                swiftWriter: swiftWriter, emissionContext: context.GetEmissionContext()));
                        if (emitted)
                        {
                            emittedOperatorSymbols.Add(operatorDecl.OperatorSymbol);
                            emittedOperators.Add(operatorDecl);
                        }
                    }
                    else
                    {
                        ReportCollector.RecordMemberSkipped(operatorDecl, SkipReason.UnsupportedType, $"Operator '{operatorDecl.OperatorSymbol}' has no C# equivalent.");
                    }
                }
                // Handle paired operators (e.g., if == is defined but != is not)
                // Use typeNameWithGenerics to ensure generic types have proper type parameters in operator signatures
                operatorHandler.ValidateAndEmitPairs(csWriter, emittedOperators, typeNameWithGenerics, emittedOperatorSymbols, env.TypeDatabase, isProjectedAsClass);

                bool hasEquality = emittedOperatorSymbols.Contains("==");
                bool hasInequality = emittedOperatorSymbols.Contains("!=");

                // Add Equatable support if the struct conforms to Equatable.
                // Pass SwiftWriter + context for @_cdecl equality wrapper (avoids CallConvSwift crash).
                var SwiftEquatableMethodWriter = new EqualityMethodsWriter(csWriter, structDecl, isProjectedAsClass, typeNameWithGenerics, hasEquality, hasInequality, swiftWriter, context.GetEmissionContext(), env.TypeDatabase.AsyncLibraryName, env.TypeDatabase);
                SwiftEquatableMethodWriter.WriteSwiftEquatableImplementation();
                // A `==` without Equatable still makes C# require Equals/GetHashCode (CS0660/CS0661).
                if (!SwiftEquatableMethodWriter.ImplementsEquatable)
                    operatorHandler.EmitObjectEqualityOverrides(csWriter, typeNameWithGenerics);
                ISwiftObjectMethodWriter.WriteFrozenStructImplementation(pinvokeHelperContext, isProjectedAsClass, emitBoxable: interfaces.Contains("Swift.Runtime.IExistentialBoxable"));

                ToStringHelper.EmitToStringIfDescriptionExists(csWriter, structDecl, propertyRenames);

                // Collect property names (post-rename) for method/property collision detection
                var propertyNames = new HashSet<string>(structDecl.Properties.Select(p =>
                    NameProvider.GetFinalMemberName(
                        NameProvider.GetPropertyName(p, structDecl), propertyRenames)));
                // Nested type names collide with method names in C# (CS0102) — reserve the EMITTED
                // leaf so a renamed nested type (e.g. Entry → EntryInfo) forces a method projecting
                // to the renamed name to disambiguate, not one projecting to the pre-rename name.
                foreach (var nestedType in structDecl.Types)
                    propertyNames.Add(NameProvider.GetEmittedNestedTypeLeafName(nestedType, env.TypeDatabase));
                // The native-width companions the property pass just placed are properties too.
                NameProvider.AddNativeWidthCompanionNames(structDecl, propertyNames);
                NameProvider.AddSynthesizedMemberNames(structDecl, env.TypeDatabase, propertyNames);

                SubscriptHandler.EmitSubscripts(csWriter, swiftWriter, structDecl, env.TypeDatabase, conductor, childContext, _logger);

                var emissionCtx = context.GetEmissionContext();
                emissionCtx?.PushTypeNesting(typeNameWithGenerics);
                base.HandleBaseDecl(csWriter, swiftWriter, structDecl.Types, conductor, env.TypeDatabase, childContext);
                emissionCtx?.PopTypeNesting();
                // Demote the raw makeAsyncIterator to [EditorBrowsable(Never)] BEFORE the
                // method loop when this type gets the IAsyncEnumerable bridge below, so the
                // idiomatic await-foreach surface — not the raw factory — shows in IntelliSense.
                AsyncSequenceEmitter.TryHideRawIteratorSurface(structDecl, env.TypeDatabase);
                base.HandleBaseDecl(csWriter, swiftWriter, structDecl.Methods, conductor, env.TypeDatabase, childContext, propertyNames);

                // Emit concrete protocol specializations (e.g., func hash<D: DataProtocol>(data: D))
                // Must be inside the class body — these emit instance/static methods.
                var specEngine = context.GetEmissionContext().SpecializationEngine;
                if (specEngine != null)
                {
                    ConcreteProtocolSpecializationEmitter.EmitConcreteSpecializations(
                        csWriter, swiftWriter, structDecl,
                        env.TypeDatabase, context.GetEmissionContext(), specEngine, _logger);
                }

                // ContiguousBytes → byte[] ToArray(): the bytes `withUnsafeBytes` exposes. Only the
                // class projection holds the value behind `_payload`, which the export reads.
                if (isProjectedAsClass)
                    ContiguousBytesExportEmitter.EmitIfContiguousBytes(
                        csWriter, swiftWriter, structDecl, typeNameWithGenerics, env.TypeDatabase,
                        context.GetEmissionContext(), pinvokeHelperContext, propertyNames, _logger);

                // AsyncSequence → IAsyncEnumerable<T>: emit GetAsyncEnumerator that
                // adapts the Swift iterator's NextAsync(ct) → Task<T?> to
                // IAsyncEnumerator<T>. Interface adoption is added by GetImplementedInterfaces.
                AsyncSequenceEmitter.TryEmitAsyncEnumerableBridge(csWriter, structDecl, env.TypeDatabase);

                // OptionSet's bitwise surface lives in Swift protocol extensions and carries no ABI
                // symbols, so it is synthesized over the type's own RawValue/init(rawValue:). Runs
                // here — after the property and method loops — because the gate reads what those
                // loops actually emitted, not what the declaration promised.
                OptionSetOperatorEmitter.EmitIfOptionSet(
                    csWriter, structDecl, typeNameWithGenerics, env.TypeDatabase,
                    isReferenceType: isProjectedAsClass,
                    emittedOperatorSymbols, propertyNames, _logger);

                // A listed interface's method requirement whose witness this type emits under its own
                // C# name is implemented explicitly under the interface's name, forwarding to it.
                RequirementBridgeEmitter.Emit(csWriter, structDecl, interfaces, typeNameWithGenerics, conformanceValidator, env.TypeDatabase);

                // Codable JSON round-trip is intentionally NOT emitted here. FrozenStructHandler
                // covers ClassWithBufferStruct projections, which expose `_payload` + `PayloadBuffer<Buffer>`
                // but NOT the `_payloadSize`/`NewFromPayloadCore` primitives the JSON decoder factory
                // relies on. JSON is only emitted for the ClassWithOpaquePayload pattern emitted
                // by NonFrozenStructHandler; ClassWithBufferStruct support is tracked separately.

                csWriter.Indent--;
                csWriter.WriteLine("}");
                csWriter.WriteLine();

                // Emit constrained-extension specialization classes (e.g., extension X where T == Concrete).
                // A nested type cannot host these static extension classes after its own body
                // (still inside the enclosing type, CS1109); see NamespaceScopeEmission.
                NamespaceScopeEmission.EmitOrDefer(csWriter, swiftWriter, structDecl, context, nsWriter =>
                    ConstrainedExtensionEmitter.EmitConstrainedExtensions(
                        nsWriter, swiftWriter, structDecl,
                        env.TypeDatabase, context.GetEmissionContext(), _logger));

                // Generic-parent CSM: per-parent-conformer static extension classes.
                // Must live outside the parent's body so the receiver can close over the generic.
                if (specEngine != null)
                {
                    ConcreteProtocolSpecializationEmitter.EmitConcreteSpecializationsForGenericParent(
                        csWriter, swiftWriter, structDecl,
                        env.TypeDatabase, context.GetEmissionContext(), specEngine, _logger);

                    // Typed KeyPath singleton trampolines for closed conformers.
                    // Frozen generic structs reach this handler whenever their generic
                    // parameters lift them out of the value-type path; singletons emit
                    // at the same window as CSM.
                    KeyPathSingletonEmitter.EmitKeyPathSingletonsForGenericParent(
                        csWriter, swiftWriter, structDecl,
                        env.TypeDatabase, context.GetEmissionContext(), specEngine, _logger);

                    // Per-V Sort overloads for unconstrained-V keypath-sort methods on
                    // a frozen struct generic parent. The emitter branches receiver-kind
                    // internally; mutating methods get the `var __self` + pointee
                    // write-back pattern.
                    KeyPathBagValueSpecializationEmitter.EmitRouteCSpecializationsForGenericParent(
                        csWriter, swiftWriter, structDecl,
                        env.TypeDatabase, context.GetEmissionContext(), specEngine, _logger);
                }

                // Emit P/Invoke helper class(es) after the main struct.
                // If this is a nested generic inside a generic parent, defer emission
                // (emitting here would still be inside the outer generic type → CS7042).
                if (ownPInvokeContext != null)
                {
                    if (context.PInvokeHelperContext != null)
                        context.DeferredPInvokeHelperContexts.Add(ownPInvokeContext);
                    else
                    {
                        ownPInvokeContext.EmitHelperClass(csWriter);
                        foreach (var deferred in context.DeferredPInvokeHelperContexts)
                            deferred.EmitHelperClass(csWriter);
                        context.DeferredPInvokeHelperContexts.Clear();
                    }
                }
                NamespaceScopeEmission.DrainAfterOutermost(csWriter, structDecl, context);
            }
        }

        // ComputePropertyRenames is now centralized in NameProvider.

        /// <summary>
        /// How a frozen struct's stored field is laid out in the blitted Buffer.
        /// </summary>
        internal enum FrozenFieldLayoutKind
        {
            /// <summary>Emit a typed C# backing field (blittable value type).</summary>
            TypedField,
            /// <summary>Emit one or more IntPtr backing words sized by <c>byteSize</c>.</summary>
            IntPtrFields,
            /// <summary>
            /// The field's inline byte size is not derivable cross-compile (a generic value-type
            /// instantiation with no persisted size and no live metadata). The containing struct
            /// must fail closed and be skipped rather than emit a guessed Buffer layout.
            /// </summary>
            Indeterminate,
        }

        /// <summary>
        /// Classifies how a frozen struct's stored field is emitted into the blitted Buffer, and —
        /// for reference-managed fields — resolves the exact inline byte size that the Buffer must
        /// reserve. Shared by the field-emission loop and <see cref="HasIndeterminateBufferLayout"/>
        /// so the skip decision and the emitted layout can never drift apart.
        /// </summary>
        /// <param name="container">
        /// The struct storing the field. A specialization of a generic struct its module declares
        /// (<c>Box&lt;Int&gt;</c>) has no record of its own, so its size is laid out from the
        /// declaration with its arguments bound.
        /// </param>
        internal static FrozenFieldLayoutKind ClassifyFrozenStructField(
            TypeSpec fieldTypeSpec, ITypeDatabase typeDatabase, out int byteSize, StructDecl? container = null)
        {
            byteSize = IntPtr.Size;

            // Optional<T> stored field. The generic Swift.Optional TypeRecord has no concrete
            // InlineSize (it varies by T), so resolve the inner type's size directly. Some
            // registrations mark Optional with RequiresMemoryManagement, others don't (enum kind) —
            // either way Optional<T> in a frozen struct Buffer needs IntPtr-based emission.
            if (SwiftValueLayout.TryComputeOptionalInlineSize(fieldTypeSpec, typeDatabase, out byteSize, out bool optionalIndeterminate))
                return FrozenFieldLayoutKind.IntPtrFields;
            if (optionalIndeterminate)
                return FrozenFieldLayoutKind.Indeterminate;

            // A tuple, a function value or a protocol composition has no record and no C# field type
            // to mirror it by, so only Swift's layout of it can place it; the Buffer planner does that
            // ahead of this classification, and without that plan the struct is not laid out.
            if (fieldTypeSpec is not NamedTypeSpec && !(fieldTypeSpec is TupleTypeSpec { IsEmptyTuple: true }))
                return FrozenFieldLayoutKind.Indeterminate;

            // Direct (non-optional) stored field.
            if (!typeDatabase.TryGetTypeRecord(fieldTypeSpec, out var fieldRecord))
                return FrozenFieldLayoutKind.TypedField; // unresolved → fall back to a typed C# field (existing behavior)

            // An over-aligned field breaks the Buffer's layout whatever its size is and whichever arm
            // would otherwise emit it: the Buffer is packed sequentially at pointer granularity and
            // cross-compile carries no [StructLayout(Size = …)], so the interior pad Swift inserts
            // before the field is simply absent and every later field — and the total width — comes
            // out short. Checked ahead of the memory-management split so a TRIVIAL over-aligned
            // field (a plain struct or a no-payload enum, which never reaches the reference-managed
            // resolver) fails closed too, not only a reference-bearing one.
            if (fieldRecord.HasUnknownCustomAlignment)
                return FrozenFieldLayoutKind.Indeterminate;

            // Same refusal when the alignment IS recorded and exceeds a pointer word. This arm is
            // what catches it on the TRIVIAL path, where no size resolver runs at all.
            if (fieldRecord.DeclaredLayout is { } fieldLayout && fieldLayout.Alignment > IntPtr.Size)
                return FrozenFieldLayoutKind.Indeterminate;

            if ((fieldRecord.Flags & TypeRecordFlags.RequiresMemoryManagement) != 0)
            {
                // Reference-managed field (Swift.String is 16 bytes / 2 words but was once mapped to
                // a single IntPtr, causing heap overflow and SIGSEGV). Resolve the true inline size;
                // a per-instantiation generic value type that can't be sized fails closed.
                if (SwiftValueLayout.TryResolveReferenceFieldSize(fieldRecord, fieldTypeSpec, out byteSize))
                    return FrozenFieldLayoutKind.IntPtrFields;
                if (container is not null && TryLayOutSpecialization(fieldTypeSpec, fieldRecord, typeDatabase, container, out byteSize))
                    return FrozenFieldLayoutKind.IntPtrFields;
                return FrozenFieldLayoutKind.Indeterminate;
            }

            return FrozenFieldLayoutKind.TypedField;
        }

        /// <summary>
        /// The inline size of a specialization of a generic struct the container's module declares,
        /// laid out from that declaration with each parameter bound to its argument. The Buffer mirrors
        /// it as pointer words, so only a layout of whole, pointer-aligned words is placed; a resilient,
        /// unknown, address-only or sub-word specialization is not.
        /// </summary>
        private static bool TryLayOutSpecialization(TypeSpec fieldTypeSpec, TypeRecord fieldRecord, ITypeDatabase typeDatabase,
            StructDecl container, out int byteSize)
        {
            byteSize = IntPtr.Size;
            if (fieldRecord.Kind != TypeRecordKind.Struct || fieldTypeSpec is not NamedTypeSpec { GenericParameters.Count: > 0 }
                || fieldRecord.SwiftTypeName.Module != container.SwiftTypeName.Module)
                return false;
            // The field is emitted as pointer words, so only a specialization laid out in whole words
            // keeps the fields after it where Swift puts them.
            var layout = SwiftLayoutResolver.ForModuleOf(container, typeDatabase).Resolve(fieldTypeSpec).Layout;
            if (layout is null || layout.Alignment != IntPtr.Size || layout.Size % IntPtr.Size != 0)
                return false;
            byteSize = layout.Size;
            return true;
        }

        /// <summary>
        /// True when <paramref name="structDecl"/> is projected as a Buffer-backed class
        /// (<see cref="MarshallingHelpers.IsFrozenStructProjectedAsClass"/>) and at least one of its
        /// stored fields has an inline size that cannot be derived cross-compile. Such a struct must
        /// be skipped — emitting a guessed Buffer layout mis-sizes the blit and corrupts the heap.
        /// A <see cref="TypeSkipConditions"/> entry, so the handler skip, the member-pruning
        /// pre-pass, and the tombstone registrar all see the same decision.
        /// </summary>
        internal static bool HasIndeterminateBufferLayout(StructDecl structDecl, ITypeDatabase typeDatabase)
        {
            if (!typeDatabase.TryGetTypeRecord(structDecl.SwiftTypeName, out var typeRecord))
                return false;
            if (MarshallingHelpers.IsFrozenStructProjectedAsClass(typeRecord))
            {
                // Swift's layout of every stored field is known: the Buffer is planned from it, and
                // whether it fits is HasBufferLayoutMismatch's question.
                if (FrozenBufferLayout.TryPlan(structDecl, typeDatabase) is not null)
                    return false;
            }
            // A by-value frozen struct mirrors each stored field by its own field, so one this
            // classification cannot place (a field with no record, an over-aligned one) leaves it
            // with no layout either.
            else if (!structDecl.IsFrozen || !MarshallingHelpers.IsTypeFrozen(typeRecord))
                return false;

            foreach (var propertyDecl in structDecl.Properties)
            {
                // Static stored fields are not part of the instance Buffer (see the emission loop), so their
                // size-derivability is irrelevant to whether the Buffer can be laid out — skip them here too.
                if (!propertyDecl.HasStorage || propertyDecl.IsStatic)
                    continue;
                if (ClassifyFrozenStructField(propertyDecl.SwiftTypeSpec, typeDatabase, out _, structDecl) == FrozenFieldLayoutKind.Indeterminate)
                    return true;
            }

            return false;
        }

        /// <summary>The first stored instance property whose type has no record (a tuple, a function value, a composition).</summary>
        internal static PropertyDecl? RecordlessStoredField(StructDecl structDecl) =>
            structDecl.Properties.FirstOrDefault(p => p.HasStorage && !p.IsStatic
                && p.SwiftTypeSpec is not NamedTypeSpec && p.SwiftTypeSpec is not TupleTypeSpec { IsEmptyTuple: true });

        /// <summary>
        /// True when <paramref name="structDecl"/> is a frozen struct projected as a BY-VALUE C# struct
        /// (NOT <see cref="MarshallingHelpers.IsFrozenStructProjectedAsClass"/>) whose emitted backing
        /// fields place at least one stored field at a different byte offset than the true Swift layout.
        ///
        /// <para><c>Optional&lt;primitive&gt;</c> fields are emitted as whole 8-byte <c>IntPtr</c> words
        /// (<see cref="EmitIntPtrFields"/>), but Swift packs many optionals tighter than their emitted
        /// word. Two distinct ways an optional over-pads: (a) sub-word optionals (Bool?=1B align1,
        /// Int8?=2B, Int16?=3B align2, Int32?/Float?=5B align4, …); and (b) tag-extended whole-word VALUE
        /// optionals (Int?/Int64?/UInt64?/Double?=9B align8 — the payload uses every bit, so Swift appends
        /// a separate tag byte and rounds to a 16-byte stride, while C# emits two IntPtr words = 16B at
        /// offset granularity 8). In BOTH cases the Swift inline size (9 or sub-word) is smaller than the
        /// emitted IntPtr backing (8 or 16). When such an over-padded optional precedes another stored
        /// field, the next field's Swift offset (packed) and C# offset (word-aligned) diverge, so a
        /// by-value cdecl pass reads that field's bytes from the wrong register/stack slot and corrupts the
        /// value. We fail closed and skip rather than emit a corrupting binding.</para>
        ///
        /// <para>Detection simulates BOTH layouts field-by-field — a count of over-padded optionals is
        /// neither necessary nor sufficient: a lone Int32? and two adjacent Int32? both lay out
        /// identically in C# and Swift, while Bool?+Int32?, Int?+Int32?, and Int64?+Int8 diverge. Only
        /// per-field START OFFSET divergence is treated as a defect: it is unconditionally corrupting (a
        /// field's bytes land in the wrong slot) independent of ABI register-padding. A pure trailing-stride
        /// difference with all offsets equal is absorbed by the ≤16-byte register classification (and by the
        /// emitted <c>[StructLayout(Size=…)]</c> when live metadata is present), so it is intentionally NOT
        /// a skip trigger — that would over-suppress 1–3 byte single-optional structs that pass correctly.
        /// The over-pad signal is <c>csSize != swiftSize</c> (NOT alignment), so a whole-word value optional
        /// such as <c>Int64?</c> that pushes a following field is caught; only reference-width optionals
        /// (<c>String?</c>/<c>class?</c> — exactly one 8-byte word, no tag byte, <c>csSize == swiftSize</c>)
        /// and typed-only structs are unaffected. Bails (no skip) on any field whose layout is not precisely
        /// derivable, preserving existing behavior. A <see cref="TypeSkipConditions"/> entry. (Method name
        /// retains the historical "SubWord" label; it now covers every over-padded optional.)</para>
        /// </summary>
        internal static bool HasSubWordOptionalLayoutMismatch(StructDecl structDecl, ITypeDatabase typeDatabase)
        {
            // By-value risk applies ONLY to a struct projected BY VALUE — a FROZEN struct (the decl
            // carries the @frozen marker, exactly the gate FrozenStructHandlerFactory.Handles keys off).
            // A NON-frozen struct is projected as ClassWithOpaquePayload (an opaque SafeHandle that is
            // pointer-passed and filled by Swift accessors) and never lowers through a by-value ABI, so
            // sub-word packing cannot corrupt it. The original guard only excluded the Buffer-class case
            // below, so a non-frozen struct with sub-word Optional<primitive> fields (e.g. two `Bool?`
            // stored properties) wrongly satisfied the gate and was added to the TypeSkipPrePass skip set
            // that ReferencesUnsupportedModule consults — silently dropping the struct's own constructor
            // and static factories even though the type itself still emits.
            if (!structDecl.IsFrozen)
                return false;

            // A frozen struct with ref-type fields is projected as a Buffer-backed class
            // (ClassWithBufferStruct): pointer-passed as an opaque Buffer Swift fills via accessors, so
            // its over-sized Buffer likewise never lowers through a by-value ABI.
            if (typeDatabase.TryGetTypeRecord(structDecl.SwiftTypeName, out var typeRecord) &&
                MarshallingHelpers.IsFrozenStructProjectedAsClass(typeRecord))
                return false;

            return EmittedOffsetsDiverge(structDecl, typeDatabase);
        }

        /// <summary>
        /// Simulates the per-field emission's layout against Swift's and reports whether an over-padded
        /// IntPtr-word field moves a later field. Bails (false) on any field whose layout is not
        /// precisely derivable.
        /// </summary>
        private static bool EmittedOffsetsDiverge(StructDecl structDecl, ITypeDatabase typeDatabase)
        {
            int swiftCursor = 0, csCursor = 0;
            bool anyOverPaddedOptional = false;
            bool offsetDiverged = false;
            foreach (PropertyDecl propertyDecl in structDecl.Properties)
            {
                // Static stored fields do not participate in the instance's by-value layout; advancing the
                // cursors for them would fabricate a false offset divergence. Skip, matching the emission loop.
                if (!propertyDecl.HasStorage || propertyDecl.IsStatic)
                    continue;
                if (!TryGetFrozenFieldLayout(propertyDecl.SwiftTypeSpec, typeDatabase, structDecl,
                        out int swiftSize, out int swiftAlign, out int csSize, out int csAlign,
                        out bool isOverPaddedOptional))
                    return false; // layout not precisely derivable → preserve existing behavior (no skip)

                anyOverPaddedOptional |= isOverPaddedOptional;

                int swiftOffset = SwiftValueLayout.AlignUp(swiftCursor, swiftAlign);
                int csOffset = SwiftValueLayout.AlignUp(csCursor, csAlign);
                if (swiftOffset != csOffset)
                    offsetDiverged = true;

                swiftCursor = swiftOffset + swiftSize;
                csCursor = csOffset + csSize;
            }

            // Fire only when an over-padded optional actually participates AND a field offset diverges;
            // offset divergence cannot arise without an over-padded optional, so the gate is a guard rail.
            return anyOverPaddedOptional && offsetDiverged;
        }

        /// <summary>
        /// True when <paramref name="structDecl"/> is a <c>~Copyable</c> struct that would take the
        /// BY-VALUE C# struct projection — frozen, with no reference-bearing stored field, so
        /// <see cref="MarshallingHelpers.IsFrozenStructProjectedAsClass"/> is false. Such a struct must
        /// be refused: a plain C# struct gives a move-only Swift value full copy semantics.
        ///
        /// <para>The by-value projection has no <c>Payload</c>, which is what the consumed-ownership
        /// preflight reads to enforce a <c>consuming</c> parameter's lifetime, so every member that
        /// borrows or consumes the type fails to compile and is withdrawn by the C# verify-recover loop.
        /// That much the compiler catches on its own. What it cannot catch is the type declaration left
        /// standing behind those withdrawals: it compiles cleanly while being unsound in three ways at
        /// once — <c>Dispose()</c> is emitted as a no-op even when the Swift type has a <c>deinit</c>
        /// (so the deinit never runs), C# struct assignment duplicates a value Swift guarantees is
        /// unique, and <c>MarshalToSwift</c> copies it through the value witness table's
        /// <c>InitializeWithCopy</c>. A consumer is left holding a type whose entire callable surface has
        /// been withdrawn and whose remaining operations silently violate move-only semantics, so the
        /// honest surface is no type at all.</para>
        ///
        /// <para>Deliberately narrow: a <c>~Copyable</c> struct that is NOT projected by value is
        /// already handled correctly and must keep emitting. A non-frozen one projects as
        /// ClassWithOpaquePayload and a frozen one carrying a reference-bearing field projects as
        /// ClassWithBufferStruct; both own a real <c>SwiftSafeHandle</c> payload, so the preflight's
        /// <c>IsConsumed</c> guard and <c>MarkConsumed()</c> hand-over both emit and the whole member
        /// surface binds. Widening this predicate to every <c>~Copyable</c> struct would withdraw that
        /// working surface. A <see cref="TypeSkipConditions"/> entry, so the handler skip, the
        /// member-pruning pre-pass, and the tombstone registrar all see the same decision.</para>
        /// </summary>
        internal static bool HasNonCopyableValueProjection(StructDecl structDecl, ITypeDatabase typeDatabase)
        {
            // Only a frozen struct is projected by value; a non-frozen one is ClassWithOpaquePayload.
            // Mirrors the by-value gate in HasSubWordOptionalLayoutMismatch.
            if (!structDecl.IsFrozen)
                return false;

            if (!typeDatabase.TryGetTypeRecord(structDecl.SwiftTypeName, out var typeRecord))
                return false;

            if ((typeRecord.Flags & TypeRecordFlags.NonCopyable) == 0)
                return false;

            // Reference-bearing frozen structs project as a Buffer-backed class that does carry a
            // payload, so they keep their working consumed-ownership handling.
            return !MarshallingHelpers.IsFrozenStructProjectedAsClass(typeRecord);
        }

        /// <summary>
        /// Resolves the Swift and emitted-C# inline (size, alignment) of a frozen struct stored field
        /// for <see cref="HasSubWordOptionalLayoutMismatch"/>. Returns false when the field's layout is
        /// not precisely derivable (an indeterminate-size field, or a non-primitive typed field such as a
        /// nested value struct), so the caller can preserve existing behavior rather than guess.
        /// </summary>
        private static bool TryGetFrozenFieldLayout(
            TypeSpec fieldTypeSpec, ITypeDatabase typeDatabase, StructDecl container,
            out int swiftSize, out int swiftAlign, out int csSize, out int csAlign, out bool isOverPaddedOptional)
        {
            swiftSize = swiftAlign = csSize = csAlign = 0;
            isOverPaddedOptional = false;

            switch (ClassifyFrozenStructField(fieldTypeSpec, typeDatabase, out int byteSize, container))
            {
                case FrozenFieldLayoutKind.IntPtrFields:
                    // Optional<T> / reference-managed field emitted as whole 8-byte IntPtr words.
                    swiftSize = byteSize;
                    csSize = SwiftValueLayout.AlignUp(byteSize, IntPtr.Size);
                    csAlign = IntPtr.Size;
                    if (!TryGetSwiftFieldAlignment(fieldTypeSpec, typeDatabase, out swiftAlign))
                        return false;
                    // Over-pad = the emitted IntPtr backing is larger than the Swift inline size — the
                    // sole way C#/Swift field offsets can diverge. This catches BOTH sub-word optionals
                    // (Bool?/Int32?, align<8) AND tag-extended whole-word value optionals (Int64?/Int?/
                    // Double?=9B → 16B word). A reference-width optional (String?/class?=8B) has
                    // csSize==swiftSize and never shifts a following field, so it is correctly excluded.
                    isOverPaddedOptional = csSize != swiftSize;
                    return true;

                case FrozenFieldLayoutKind.TypedField:
                    // Only fixed-width primitives have a known C#/Swift-matching layout (size == align).
                    // A non-primitive typed field (nested value struct, etc.) is not analyzable → bail.
                    if (!SwiftValueLayout.TryGetFixedWidthPrimitiveSize(fieldTypeSpec, out int primSize))
                        return false;
                    swiftSize = swiftAlign = csSize = csAlign = primSize;
                    return true;

                default: // Indeterminate — handled by HasIndeterminateBufferLayout; do not analyze here.
                    return false;
            }
        }

        /// <summary>
        /// Resolves a frozen struct stored field's Swift inline alignment: Optional&lt;T&gt; aligns to
        /// T's alignment (a fixed-width primitive aligns to its own size; a reference/class type is
        /// pointer-aligned). Returns false for any inner type whose alignment is not known here.
        /// </summary>
        private static bool TryGetSwiftFieldAlignment(TypeSpec fieldTypeSpec, ITypeDatabase typeDatabase, out int align)
        {
            align = IntPtr.Size;
            var inner = fieldTypeSpec;
            if (fieldTypeSpec is NamedTypeSpec opt &&
                opt.Name == "Swift.Optional" &&
                opt.GenericParameters.Count == 1)
                inner = opt.GenericParameters[0];

            // Fixed-width primitive: Swift alignment == its size (Bool=1, Int16=2, Int32=4, Int64/Double=8).
            if (SwiftValueLayout.TryGetFixedWidthPrimitiveSize(inner, out int primSize))
            {
                align = primSize;
                return true;
            }
            // Reference-managed / class inner: pointer-aligned.
            if (typeDatabase.TryGetTypeRecord(inner, out var rec) &&
                ((rec.Flags & TypeRecordFlags.RequiresMemoryManagement) != 0 || rec.Kind == TypeRecordKind.Class))
            {
                align = IntPtr.Size;
                return true;
            }
            return false; // unknown alignment → caller bails (no skip)
        }

        /// <summary>
        /// Emits a Buffer's members from its plan: one per slot, named after the stored property with a
        /// numbered suffix when the property takes more than one.
        /// </summary>
        private static void EmitPlannedBufferFields(CSharpWriter csWriter, FrozenBufferLayout.Plan plan)
        {
            // A split field's `{name}_{i}_` can equal a sibling's `{name}_`; the later one takes another underscore.
            var taken = new HashSet<string>(StringComparer.Ordinal);
            foreach (var field in plan.Fields)
            {
                for (int i = 0; i < field.Slots.Length; i++)
                {
                    var name = field.Slots.Length == 1 ? $"{field.Property.Name}_" : $"{field.Property.Name}_{i}_";
                    while (!taken.Add(name))
                        name += "_";
                    csWriter.WriteLine($"private {field.Slots[i].CSharpType} {name};  // Note: Do not access this field directly - use the property accessors");
                }
            }
        }

        /// <summary>
        /// True when <paramref name="structDecl"/> is projected as a Buffer-backed class whose Buffer
        /// cannot hold Swift's layout: a stored field Swift places at an offset no sequential member
        /// list reaches, or, for a struct with a field whose Swift layout is not known, an emitted
        /// IntPtr-word field wider than Swift's that moves a later field. The Buffer is the value when it
        /// crosses by value, so such a struct would read and return its fields from the wrong bytes. A
        /// <see cref="TypeSkipConditions"/> entry.
        /// </summary>
        internal static bool HasBufferLayoutMismatch(StructDecl structDecl, ITypeDatabase typeDatabase, out string? detail)
        {
            detail = null;
            if (!structDecl.IsFrozen
                || !typeDatabase.TryGetTypeRecord(structDecl.SwiftTypeName, out var typeRecord)
                || !MarshallingHelpers.IsFrozenStructProjectedAsClass(typeRecord))
                return false;
            var plan = FrozenBufferLayout.TryPlan(structDecl, typeDatabase);
            if (plan is not null)
            {
                detail = plan.Mismatch;
                return detail is not null;
            }
            if (!EmittedOffsetsDiverge(structDecl, typeDatabase))
                return false;
            detail = "an IntPtr-word field is wider than the Swift field it mirrors and moves a later stored property off its Swift offset";
            return true;
        }

        /// <summary>
        /// Emits IntPtr-based backing fields for a frozen struct Buffer field.
        /// Fields larger than one pointer word get numbered suffixes (_0_, _1_, etc.).
        /// </summary>
        private static void EmitIntPtrFields(CSharpWriter csWriter, string fieldName, int fieldSize)
        {
            // A negative width can only come from a corrupt module database, and rounding it up would
            // land on wordCount <= 1 — i.e. a single pointer standing in for an arbitrary size, the
            // exact silent under-size this walk exists to prevent. Refuse loudly instead, as the
            // indeterminate arm above does.
            if (fieldSize < 0)
            {
                throw new InvalidOperationException(
                    $"Frozen struct Buffer field '{fieldName}' resolved to a negative inline size ({fieldSize}); " +
                    "the module database entry for its type is not usable.");
            }
            // Divide first rather than round the size up with `fieldSize + IntPtr.Size - 1`: that add
            // wraps negative for a size near int.MaxValue, landing on wordCount <= 1 — one pointer
            // standing in for an enormous field, which is the silent under-size again.
            int wordCount = fieldSize / IntPtr.Size + (fieldSize % IntPtr.Size == 0 ? 0 : 1);
            if (wordCount <= 1)
            {
                csWriter.WriteLine($"private IntPtr {fieldName}_;  // Note: Do not access this field directly - use the property accessors");
            }
            else
            {
                for (int i = 0; i < wordCount; i++)
                {
                    csWriter.WriteLine($"private IntPtr {fieldName}_{i}_;  // Note: Do not access this field directly - use the property accessors");
                }
            }
        }
    }
}
