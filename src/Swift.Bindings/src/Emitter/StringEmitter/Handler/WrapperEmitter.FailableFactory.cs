// Copyright (c) Microsoft Corporation.
// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System.CodeDom.Compiler;

namespace BindingsGeneration
{
    internal partial class WrapperEmitter
    {
        /// <summary>
        /// Emits a static factory method for failable initializers (init?).
        /// Instead of a constructor, generates a TryCreate method that returns null on failure.
        /// </summary>
        /// <param name="csWriter">The CSharpWriter instance.</param>
        internal void EmitFailableFactory(CSharpWriter csWriter)
        {
            // Every use below is a TYPE reference (the `out` parameter, the metadata lookup,
            // the construction expressions), so a generic parent must carry its parameter
            // list — the bare leaf name has the wrong arity and binds to nothing (or, when a
            // namespace shares the type's name, resolves to the namespace instead).
            var typeName = GetResolvedTypeName();
            if (_env.ParentDecl is TypeDecl parentTypeDecl && parentTypeDecl.IsGeneric)
                typeName += GenericTypeEmitter.GetGenericParameterList(parentTypeDecl);

            // Support both struct and class parents
            bool isFrozenValue = false;
            TypeRecord typeRecord;
            if (_env.ParentDecl is StructDecl structDecl)
            {
                typeRecord = _env.TypeDatabase.GetTypeRecordOrThrow(structDecl.SwiftTypeName);
                isFrozenValue = MarshallingHelpers.IsTypeFrozen(typeRecord) && !MarshallingHelpers.RequiresMemoryManagement(typeRecord);
            }
            else if (_env.ParentDecl is ClassDecl classDecl)
            {
                typeRecord = _env.TypeDatabase.GetTypeRecordOrThrow(classDecl.SwiftTypeName);
                // Classes are never frozen value types
                isFrozenValue = false;
            }
            else if (_env.ParentDecl is EnumDecl)
            {
                // An enum reaching the constructor path is projected as a class over an opaque
                // payload, frozen or not, so it takes the copy-out arm like a non-frozen struct.
                isFrozenValue = false;
            }
            else
            {
                return;
            }

            // A failable CLASS init routed through a @_cdecl wrapper returns a nullable retained
            // class pointer directly (Unmanaged.passRetained(...).toOpaque(), or nil) — there is no
            // Optional<Self> buffer. The P/Invoke returns IntPtr (Zero == nil), matching the Swift
            // wrapper and the non-failable class convention. Struct failable inits (and CallConvSwift
            // class inits) keep the indirect SwiftOptional<Self> buffer path below.
            bool isClassCdecl = _env.MethodDecl.UsesCdeclConstructorWrapper && _env.ParentDecl is ClassDecl;
            bool tracksOptionalResultLive = !isClassCdecl && !(_env.MethodDecl.UsesCdeclConstructorWrapper && isFrozenValue);
            var resultLiveName = new SyntheticNameScope(_wrapperSignature.Parameters.Select(p => p.Name)
                .Append(ReturnLocalName)).Reserve("__failableResultLive");

            // Emit error helper P/Invokes and closure callbacks before factory body
            EmitErrorHelperPInvokes(csWriter);
            bool hasClosures = _env.MethodDecl.CSSignature.Skip(1).Any(_env.ClosureHandler.IsClosure);
            if (hasClosures)
            {
                EmitClosureCallbacks(csWriter);
            }

            // Out-param name, resolved ahead of the documentation, whose param tag has to name it.
            // On the indirect (struct / CallConvSwift class) path the P/Invoke writes into
            // resultBuffer and ReturnLocalName is unused, so the out param can safely reuse it (and inherits
            // its collision-avoidance against any init? param projected as "result"). On the class-cdecl path
            // ReturnLocalName is the P/Invoke return local, so the out param MUST be a distinct identifier:
            // the plan already reserved "result" for it (ResolveReturnLocalName), so take the conventional
            // "result" here while still stepping around any projected parameter that uses that name.
            string resultName;
            if (isClassCdecl)
            {
                var outParamNames = new HashSet<string>(
                    _env.MethodDecl.CSSignature.Skip(1).Select(NameProvider.GetCSharpParameterName));
                resultName = "result";
                if (outParamNames.Contains(resultName)) resultName = "__resultOut";
                for (var i = 1; outParamNames.Contains(resultName); i++) resultName = $"__resultOut{i}";
            }
            else
            {
                resultName = ReturnLocalName;
            }

            // The failable factory has never surfaced the per-member @MainActor marker, so it carries
            // no matching remark either.
            EmitMemberDocumentation(csWriter, failableResultName: resultName, includeMainActorRemarks: false);
            EmitFallbackAttribute(csWriter);
            // Capture ahead of the attributes and signature so a CONSUME-degraded parameter — discovered
            // only once the body's marshalling has been emitted — can still have its marker injected in
            // front of them. Same contract as the method and constructor paths.
            var preSignatureCheckpoint = csWriter.Checkpoint();
            // A factory that is about to become a throwing tombstone has to say so on the declaration,
            // not only in the exception text — otherwise the one compile-time notice a consumer gets
            // before calling something that cannot work is missing on this member kind alone. The marker
            // is emitted ONLY for that case: this path has never carried the advisory direct-CallConvSwift
            // marker, and turning it on for every failable factory would surface a new obsoletion warning
            // on members whose call route is unchanged.
            // A deprecated failable init still has to say so: the factory is the only member a consumer
            // calls in its place, so the Swift deprecation goes on it as the plain [Obsolete] every other
            // member kind carries (the tombstone marker above already folds the deprecation in).
            if (WrapperValidation.IsAbiFloorTombstoned(_env))
                EmitSafetyObsolete(csWriter, _env.FailableFactoryName ?? "TryCreate");
            else
                EmitDeprecationObsolete(csWriter);
            // Emit signature: public static bool TryCreate(params, out TypeName result)
            var accessModifier = NameProvider.GetAccessModifier(_env.MethodDecl.IsSynthesizedAccessor);
            // _needsUnsafeBody is already true: SyncMethodPlan.RequiresUnsafe returns true for all constructors
            // FB-1b: a failable init whose projected TryCreate signature collided with an earlier sibling
            // is recovered under a distinguishing-label-suffixed factory name (e.g. TryCreateWithMessengerPageId);
            // the first-declared/no-collision case keeps the plain "TryCreate".
            var factoryName = _env.FailableFactoryName ?? "TryCreate";
            // A failable init emits neither under its declared name nor with its declared parameter
            // list: it becomes a static factory carrying an extra trailing `out` result. Record both
            // halves so the API manifest describes the member that was written.
            _emissionContext.RecordEmittedApiShape(
                _env.MethodDecl,
                csharpName: factoryName,
                parameterPortion: ModuleEmissionContext.FormatParameterPortion(
                    _wrapperSignature.ApiSurfaceParameterTypes().Append($"out {typeName}")));
            csWriter.WriteLine($"{accessModifier} static bool {factoryName}({_wrapperSignature.ParametersStringWithoutDefaults()}{(_wrapperSignature.Parameters.Count > 0 ? ", " : "")}out {typeName} {resultName})");
            // ABI floor, same contract as the method and constructor paths: capture the body start so a
            // failable init with no ABI-correct call route can have its call replaced by a throw once the
            // body has been emitted. A throw satisfies the `out` parameter's definite assignment, so the
            // replaced body needs no assignment to it.
            var abiFloorBodyCheckpoint = csWriter.Checkpoint();
            EmitBodyStart(csWriter);
            EmitAvailabilityGuard(csWriter);
            EmitUnsafeBlockStart(csWriter);
            EmitMarshallingBaseAliases(csWriter);
            EmitNonCopyableArgumentPreflight(csWriter);

            // Declare TypeMetadata, payload, and GCHandle variables for generic/closure args.
            // Existential heap pointers are declared at the unsafe-block top scope so the
            // matching `NativeMemory.Free(...)` in the finally below can see them.
            EmitDeclarationsForAllocations(csWriter);
            EmitExistentialHeapDeclarations(csWriter);
            // The finally below restores each @convention(c) slot this factory writes.
            EmitConventionCSlotSaveDeclarations(csWriter, needsTryFinally: true);

            // For the indirect (struct / CallConvSwift class) path we need Self + SwiftOptional<Self>
            // metadata and a heap buffer to receive Optional<Self>. The class-cdecl path returns the
            // pointer directly, so it needs none of that.
            if (!isClassCdecl)
            {
                // Get metadata for Self type
                csWriter.WriteLine($"var {SelfMetadataName} = TypeMetadata.GetTypeMetadataOrThrow<{typeName}>();");
                csWriter.WriteLine();

                // Get metadata for SwiftOptional<Self>
                var optionalMetadataCall = _env.PInvokeHelperContext != null
                    ? $"{_env.PInvokeHelperContext.HelperClassName}.PInvokesForSwiftOptional_MetadataAccessor"
                    : "PInvokesForSwiftOptional_MetadataAccessor";
                csWriter.WriteLine($"var {OptionalMetadataName} = {optionalMetadataCall}(");
                csWriter.Indent++;
                csWriter.WriteLine($"TypeMetadataRequest.Complete, {SelfMetadataName});");
                csWriter.Indent--;
                csWriter.WriteLine();

                // Allocate buffer for SwiftOptional<Self> result
                csWriter.WriteLine($"void* {ResultBufferName} = NativeMemory.AllocZeroed({OptionalMetadataName}.Size);");
                if (tracksOptionalResultLive)
                    csWriter.WriteLine($"bool {resultLiveName} = false;");
            }

            // try/finally brackets argument marshalling so SafeHandle AddRefs, GCHandles, and
            // existential heap buffers are always released — and, on the indirect path, the
            // initialized Optional<Self> value is destroyed and its storage is always freed.
            csWriter.WriteLine("try");
            csWriter.WriteLine("{");
            csWriter.Indent++;

            // Indirect path: create the result buffer variable — SwiftIndirectResult (Swift ABI) or
            // plain IntPtr (cdecl struct). The class-cdecl path takes no resultPtr (P/Invoke returns IntPtr).
            if (!isClassCdecl)
            {
                if (_env.MethodDecl.UsesCdeclConstructorWrapper)
                    csWriter.WriteLine($"var {ResultPtrName} = (IntPtr){ResultBufferName};");
                else
                    csWriter.WriteLine($"var {SwiftIndirectResultName} = new SwiftIndirectResult({ResultBufferName});");
                csWriter.WriteLine();
            }

            // Marshal arguments using existing helpers
            EmitSafeHandleAddRef(csWriter);
            EmitGenericArguments(csWriter);
            EmitBoundGenericArguments(csWriter);
            EmitClosureMarshalling(csWriter);
            EmitTypeConversions(csWriter);
            EmitCdeclFrozenStructMarshalling(csWriter);
            EmitExistentialContainerMarshalling(csWriter);
            EmitConsumedArgumentHandOvers(csWriter);
            EmitProtocolWitnessTables(csWriter);

            EmitArrayOwnershipRetain(csWriter);
            // Call P/Invoke. Indirect path writes Optional<Self> into resultBuffer; class-cdecl path
            // returns the retained class pointer (or null) into ReturnLocalName.
            EmitStringInoutWritebackScopeStart(csWriter);
            EmitPInvokeCall(csWriter);
            if (tracksOptionalResultLive)
                EmitResultLiveMarker(csWriter, resultLiveName);
            EmitInConventionOptionalCleanup(csWriter);
            EmitConsumedNonCopyableParamCleanup(csWriter);
            EmitObjCExistentialConformerKeepAlive(csWriter);

            // Write back inout generic params before error check (so mutations survive exceptions).
            // A class initializer's retained pointer is still unread here.
            EmitGenericInoutWriteback(csWriter, releaseUnreadResult: isClassCdecl);

            // Check SwiftError if the constructor throws
            EmitSwiftError(csWriter);

            if (isClassCdecl)
            {
                // Class-cdecl: the wrapper returned a nullable retained class pointer directly.
                csWriter.WriteLine($"if ({ReturnLocalName} == IntPtr.Zero) // nil");
                csWriter.WriteLine("{");
                csWriter.Indent++;
                csWriter.WriteLine($"{resultName} = default!;");
                csWriter.WriteLine("return false;");
                csWriter.Indent--;
                csWriter.WriteLine("}");
                csWriter.WriteLine();

                // Wrap the +1 (passRetained) pointer. ObjC-rooted classes adopt+retain in
                // base(NativeHandle) then DangerousRelease to balance the passRetained +1 (mirrors
                // the non-failable ObjC constructor). Non-ObjC Swift classes hand the +1 straight to
                // SwiftClassHandle via the private (SwiftHandle) constructor.
                bool isObjCRootedClass = _env.ParentDecl is ClassDecl cdRoot && cdRoot.IsObjCRooted;
                if (isObjCRootedClass)
                {
                    csWriter.WriteLine($"{resultName} = new {typeName}(new ObjCRuntime.NativeHandle({ReturnLocalName}));");
                    csWriter.WriteLine($"{resultName}.DangerousRelease();");
                }
                else
                {
                    csWriter.WriteLine($"{resultName} = new {typeName}((SwiftHandle){ReturnLocalName});");
                }
                csWriter.WriteLine("return true;");
            }
            else
            {
                // Check tag: 0 = Some, 1 = None
                // For @_cdecl frozen structs, use the @_cdecl tag helper instead of VWT->GetEnumTag.
                // VWT function pointer calls through CallConvSwift corrupt memory on Mono.
                if (_env.MethodDecl.UsesCdeclConstructorWrapper && isFrozenValue)
                {
                    var tagHelperCall = _env.PInvokeHelperContext != null
                        ? $"{_env.PInvokeHelperContext.HelperClassName}.PInvoke_GetOptionalTag"
                        : "PInvoke_GetOptionalTag";
                    csWriter.WriteLine($"uint {TagName} = {tagHelperCall}((IntPtr){ResultBufferName});");
                }
                else
                {
                    csWriter.WriteLine($"uint {TagName} = {OptionalMetadataName}.ValueWitnessTable->GetEnumTag((byte*){ResultBufferName}, {OptionalMetadataName});");
                }
                csWriter.WriteLine();
                csWriter.WriteLine($"if ({TagName} == 1) // None");
                csWriter.WriteLine("{");
                csWriter.Indent++;
                csWriter.WriteLine($"{resultName} = default!;");
                csWriter.WriteLine("return false;");
                csWriter.Indent--;
                csWriter.WriteLine("}");
                csWriter.WriteLine();

                // Extract value based on type kind
                if (isFrozenValue)
                {
                    // Frozen struct (C# value type): read value directly from the optional's payload
                    csWriter.WriteLine($"{resultName} = *({typeName}*){ResultBufferName};");
                    csWriter.WriteLine("return true;");
                }
                else
                {
                    // Non-frozen struct projected as class (opaque payload):
                    // copy payload and create instance via the private SwiftHandle/NativeHandle constructor
                    bool isObjCRooted = _env.ParentDecl is ClassDecl cd && cd.IsObjCRooted;
                    var ctorArg = isObjCRooted
                        ? $"new ObjCRuntime.NativeHandle({PayloadBufferName})"
                        : $"(SwiftHandle){PayloadBufferName}";
                    // A ~Copyable Self has no copy witness, and this lane never needed one: the
                    // Optional<Self> in the result buffer is the wrapper's own, and the finally
                    // below destroys it. Taking the payload out and clearing the live flag moves
                    // that single ownership into the C# object instead of duplicating it — the
                    // Optional carries nothing else to destroy, because the Some case we are in IS
                    // the payload. Copyable types keep the copy-and-destroy pair unchanged.
                    bool selfIsNonCopyable = WrapperValidation.IsNonCopyableStructParent(_env.ParentDecl);
                    var payloadInitWitness = selfIsNonCopyable ? "InitializeWithTake" : "InitializeWithCopy";
                    var payloadTakeHandOver = selfIsNonCopyable && tracksOptionalResultLive
                        ? $"{resultLiveName} = false;\n"
                        : string.Empty;
                    csWriter.WriteLines($$"""
                        IntPtr {{PayloadBufferName}} = (IntPtr)NativeMemory.Alloc({{SelfMetadataName}}.Size);
                        {{SelfMetadataName}}.ValueWitnessTable->{{payloadInitWitness}}((void*){{PayloadBufferName}}, {{ResultBufferName}}, {{SelfMetadataName}});
                        {{payloadTakeHandOver}}{{resultName}} = new {{typeName}}({{ctorArg}});
                        return true;
                        """);
                }
            }

            EmitStringInoutWritebackScopeEnd(csWriter);
            csWriter.Indent--;
            csWriter.WriteLine("}");
            csWriter.WriteLine("finally");
            csWriter.WriteLine("{");
            csWriter.Indent++;
            if (!isClassCdecl)
            {
                // VWT->Destroy uses a CallConvSwift function pointer.
                // For frozen value types with @_cdecl wrappers, the Destroy is a no-op
                // (no ARC reference counting needed), so skip it to avoid Mono JIT issues.
                // Non-frozen structs need Destroy for proper reference cleanup.
                if (tracksOptionalResultLive)
                {
                    csWriter.WriteLine($"if ({resultLiveName})");
                    csWriter.Indent++;
                    csWriter.WriteLine($"{OptionalMetadataName}.ValueWitnessTable->Destroy({ResultBufferName}, {OptionalMetadataName});");
                    csWriter.Indent--;
                }
                csWriter.WriteLine($"NativeMemory.Free({ResultBufferName});");
            }
            EmitExistentialContainerCleanup(csWriter);
            // Clean up generic payloads and closure GCHandles
            EmitSafeHandleRelease(csWriter);
            csWriter.Indent--;
            csWriter.WriteLine("}");

            EmitUnsafeBlockEnd(csWriter);
            EmitBodyEnd(csWriter);
            ApplyAbiFloorTombstone(csWriter, abiFloorBodyCheckpoint);
            InjectConsumeDegradedMarker(csWriter, preSignatureCheckpoint);
        }

        /// <summary>
        /// Emits the P/Invoke for the Optional tag helper @_cdecl function.
        /// Used by TryCreate to avoid VWT->GetEnumTag on Mono.
        /// Called once per type that has @_cdecl failable initializers on frozen structs.
        /// </summary>
        internal void EmitOptionalTagHelperPInvoke(CSharpWriter csWriter)
        {
            var parentTypeDecl = _env.ParentDecl as TypeDecl;
            if (parentTypeDecl == null) return;

            var entryPoint = ConstructorWrapperEmitter.GetOptionalTagSymbolName(parentTypeDecl);

            // The tag helper is an SBW_ @_cdecl emitted into the companion wrapper, so it must bind
            // the wrapper this run was configured to emit — never a constant.
            var wrapperLibrary = PInvokeEmitHelper.ResolveWrapperLibrary(_env.TypeDatabase);

            if (_env.PInvokeHelperContext != null)
            {
                _env.PInvokeHelperContext.AddDeclaration(new PInvokeDeclaration
                {
                    LibraryPath = wrapperLibrary,
                    EntryPoint = entryPoint,
                    MethodName = "PInvoke_GetOptionalTag",
                    ReturnType = "uint",
                    ParametersString = "IntPtr optionalBuffer",
                    IsAsync = false
                });
            }
            else
            {
                PInvokeEmitHelper.EmitDeclaration(csWriter, new PInvokeEmissionInfo
                {
                    LibraryPath = wrapperLibrary,
                    EntryPoint = entryPoint,
                    MethodName = "PInvoke_GetOptionalTag",
                    ReturnType = "uint",
                    ParametersString = "IntPtr optionalBuffer"
                });
                csWriter.WriteLine();
            }
        }

        /// <summary>
        /// Emits the P/Invoke for the SwiftOptional metadata accessor ($sSqMa).
        /// Called once per type that has failable initializers, to avoid duplicate declarations.
        /// </summary>
        internal void EmitOptionalMetadataAccessorPInvoke(CSharpWriter csWriter)
        {
            if (_env.PInvokeHelperContext != null)
            {
                // AddDeclaration deduplicates by method name
                _env.PInvokeHelperContext.AddDeclaration(new PInvokeDeclaration
                {
                    LibraryPath = "/usr/lib/swift/libswiftCore.dylib",
                    EntryPoint = "$sSqMa",
                    MethodName = "PInvokesForSwiftOptional_MetadataAccessor",
                    ReturnType = "TypeMetadata",
                    ParametersString = "TypeMetadataRequest request, TypeMetadata typeMetadata",
                    IsAsync = false,
                    CallingConvention = PInvokeCallingConvention.Swift,
                    EmissionContext = _emissionContext
                });
            }
            else
            {
                PInvokeEmitHelper.EmitDeclaration(csWriter, new PInvokeEmissionInfo
                {
                    LibraryPath = "/usr/lib/swift/libswiftCore.dylib",
                    EntryPoint = "$sSqMa",
                    MethodName = "PInvokesForSwiftOptional_MetadataAccessor",
                    ReturnType = "TypeMetadata",
                    ParametersString = "TypeMetadataRequest request, TypeMetadata typeMetadata",
                    CallingConvention = PInvokeCallingConvention.Swift,
                    EmissionContext = _emissionContext
                });
                csWriter.WriteLine();
            }
        }
    }
}
