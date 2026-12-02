// Copyright (c) Microsoft Corporation.
// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System.CodeDom.Compiler;
using Swift.Runtime;

namespace BindingsGeneration
{
    /// <summary>
    /// Class responsible for emitting the necessary code for ISwiftObject methods.
    /// </summary>
    class ISwiftObjectMethodWriter
    {
        private readonly IndentedTextWriter _writer;
        private readonly ITypeDatabase _typeDatabase;
        private readonly ModuleDecl _moduleDecl;
        private readonly StructDecl _structDecl;
        private readonly string _typeNameWithGenerics;
        private readonly string _constructorName;
        private readonly SwiftWriter? _swiftWriter;
        private readonly ModuleEmissionContext? _emissionCtx;

        public ISwiftObjectMethodWriter(CSharpWriter csWriter, ITypeDatabase typeDatabase, ModuleDecl moduleDecl, StructDecl structDecl, string typeNameWithGenerics, SwiftWriter? swiftWriter = null, ModuleEmissionContext? emissionCtx = null)
        {
            _writer = csWriter;
            _typeDatabase = typeDatabase;
            _moduleDecl = moduleDecl;
            _structDecl = structDecl;
            _typeNameWithGenerics = typeNameWithGenerics;
            _swiftWriter = swiftWriter;
            _emissionCtx = emissionCtx;
            // Constructor name is the type name without generic parameters (e.g., "ContentTypeInfo<T>" → "ContentTypeInfo")
            var angleBracket = typeNameWithGenerics.IndexOf('<');
            _constructorName = angleBracket >= 0 ? typeNameWithGenerics.Substring(0, angleBracket) : typeNameWithGenerics;
        }

        /// <summary>
        /// True when the emitted type projects a Swift <c>~Copyable</c> (non-copyable) struct.
        /// A non-copyable type's value witness table carries <c>__swift_cannot_copy_noncopyable_type</c>
        /// in its <c>initializeWithCopy</c>/<c>assignWithCopy</c> slots, so ANY value-witness copy of
        /// such a payload is an unconditional trap (<c>EXC_BREAKPOINT</c>) rather than a diagnosable
        /// error. Every payload handoff for these types must therefore be a MOVE
        /// (<c>InitializeWithTake</c>), with the source's ownership relinquished so the value's deinit
        /// runs exactly once. Same predicate the wrapper emitters and the metadata-accessor fallback
        /// above already branch on, so the declared semantics can never disagree with the shape.
        /// </summary>
        private bool IsNonCopyable => WrapperValidation.IsNonCopyableStructParent(_structDecl);

        /// <summary>
        /// Writes the implementation for ISwiftObject methods for non-frozen structs.
        /// </summary>
        /// <param name="pinvokeHelperContext">Optional P/Invoke helper context for generic types.</param>
        public void WriteNonFrozenStructImplementation(PInvokeHelperContext? pinvokeHelperContext = null, bool emitBoxable = false)
        {
            WriteGetTypeMetadata(pinvokeHelperContext);
            WriteNewFromPayloadNonFrozenStruct();
            // Non-frozen structs project as a class whose SafeHandle adopts the wire handle's +1.
            WritePayloadConstructionSemantics(PayloadConstructionSemantics.Adopt);
            WriteMarshalToSwiftNonFrozenStruct();
            WriteGetProtocolConformanceDescriptor(pinvokeHelperContext);
            WriteBoxAsExistential1(emitBoxable);
            RecordTypeIfNonGeneric(PayloadConstructionSemantics.Adopt);
        }

        /// <summary>
        /// Writes the implementation for ISwiftObject methods for frozen structs.
        /// </summary>
        /// <param name="pinvokeHelperContext">Optional P/Invoke helper context for generic types.</param>
        /// <param name="isProjectedAsClass">True if the frozen struct is projected as a class (already has Dispose via _payload).</param>
        public void WriteFrozenStructImplementation(PInvokeHelperContext? pinvokeHelperContext = null, bool isProjectedAsClass = false, bool emitBoxable = false)
        {
            WriteGetTypeMetadata(pinvokeHelperContext);
            WriteNewFromPayloadFrozenStruct();
            // Frozen structs that carry reference fields project as a class whose NewFromPayload
            // Alloc+InitializeWithCopy takes a fresh +1 (Copy); pure value-field frozen structs are
            // read by value (Inline). A ~Copyable payload cannot be copied at all — its value
            // witness table traps on initializeWithCopy — so its NewFromPayload MOVES the wire
            // buffer's value in (InitializeWithTake) and declares Move, which is the arm that tells
            // the marshal seam to free the moved-from buffer WITHOUT a value-witness Destroy.
            // Derive from the SAME predicates WriteNewFromPayloadFrozenStruct branches on so the
            // declared contract always matches the emitted construction shape.
            var frozenSemantics = SelectFrozenStructPayloadSemantics(
                _typeDatabase.GetTypeRecordOrThrow(_structDecl.SwiftTypeName), IsNonCopyable);
            WritePayloadConstructionSemantics(frozenSemantics);
            WriteMarshalToSwiftFrozenStruct();
            WriteGetProtocolConformanceDescriptor(pinvokeHelperContext);
            WriteBoxAsExistential1(emitBoxable);
            RecordTypeIfNonGeneric(frozenSemantics);
            if (!isProjectedAsClass)
            {
                // Frozen value-type structs have no managed resources to dispose
                _writer.WriteLine("public void Dispose() { }");
                _writer.WriteLine();
            }
        }

        /// <summary>
        /// Writes the GetTypeMetadata method for the struct along with the PInvoke method.
        /// </summary>
        /// <param name="pinvokeHelperContext">Optional P/Invoke helper context for generic types.</param>
        private void WriteGetTypeMetadata(PInvokeHelperContext? pinvokeHelperContext)
        {
            string libPath = _typeDatabase.GetLibraryPath(_moduleDecl.Name);
            // Every method below that holds the native metadata call refuses first below the type's floor.
            var metadataRefusal = MetadataWrapperEmitter.BuildMetadataRefusal(_structDecl);

            if (pinvokeHelperContext != null)
            {
                // Type metadata accessor: Swift's metadata accessor for a generic type expects
                // metadata + witness tables for any protocol-constrained generic params.
                // Use the type-metadata-accessor-specific arg/param list so the right PWTs
                // flow through. AddMetadataAccessorDeclaration transparently routes to
                // thin-mode (<= 3 args) or buffer-mode (> 3 args) on the helper side;
                // the call site below is identical in either case.
                var metadataArgs = string.Join(", ", pinvokeHelperContext.GetTypeMetadataAccessorArgumentList());
                _writer.WriteLines(MetadataWrapperEmitter.FormatGetTypeMetadataForwarder(
                    $"{pinvokeHelperContext.HelperClassName}.PInvoke_getMetadata(TypeMetadataRequest.Complete, {metadataArgs})", metadataRefusal));
                _writer.WriteLine();

                pinvokeHelperContext.AddMetadataAccessorDeclaration(libPath, _structDecl.MetadataAccessor, _emissionCtx, metadataRefusal);
            }
            else if (_swiftWriter != null && _emissionCtx != null &&
                     WrapperValidation.IsXCFrameworkMode(_typeDatabase))
            {
                // Xcframework mode: emit @_cdecl metadata wrapper.
                // Internal types are inaccessible by name — fall back to CallConvSwift.
                var moduleQualified = _structDecl.SwiftTypeName.ModuleQualifiedName;
                var moduleName = _structDecl.SwiftTypeName.Module;

                if (_structDecl.IsModuleInternal ||
                    WrapperValidation.IsNonCopyableStructParent(_structDecl))
                {
                    // Fallback: use CallConvSwift P/Invoke targeting the dylib's metadata accessor.
                    // Internal types are inaccessible by name in the wrapper.
                    // Noncopyable (~Copyable) types can't use `T.self as Any.Type` in Swift 6
                    // (Any requires Copyable conformance), so we skip the @_cdecl wrapper.
                    _writer.WriteLine("static TypeMetadata ISwiftObject.GetTypeMetadata() => PInvoke_getMetadata();");
                    _writer.WriteLine();

                    foreach (var line in MetadataWrapperEmitter.FormatSwiftAccessorImportLines(
                        libPath, _structDecl.MetadataAccessor, "PInvoke_getMetadata", hasNewModifier: false, emissionContext: _emissionCtx, refusal: metadataRefusal))
                        _writer.WriteLine(line);
                    _writer.WriteLine();
                }
                else
                {
                    var symbol = MetadataWrapperEmitter.GetMetadataSymbolName(moduleName, moduleQualified);
                    MetadataWrapperEmitter.EmitIfNeeded(_swiftWriter, moduleName, moduleQualified, symbol, _emissionCtx, _structDecl);

                    // Try wrapper DLL first (Cdecl), fall back to dylib (CallConvSwift)
                    // when the wrapper wasn't compiled for this module. For an availability-gated
                    // type the wrapper returns null below its OS floor — surfaced here as a
                    // PlatformNotSupportedException instead of a zero TypeMetadata.
                    var metadataAvailability = WrapperEmitterHelpers.MergeAvailabilityFromAncestors(null, _structDecl);
                    _writer.WriteLines(MetadataWrapperEmitter.BuildGetTypeMetadataWithFallback(metadataAvailability, moduleQualified));
                    _writer.WriteLine();

                    foreach (var line in PInvokeEmitHelper.FormatDeclarationLines(new PInvokeEmissionInfo
                    {
                        LibraryPath = _typeDatabase.AsyncLibraryName!,
                        EntryPoint = symbol,
                        MethodName = "PInvoke_getMetadata",
                        ReturnType = "TypeMetadata",
                        ParametersString = "",
                        Visibility = PInvokeVisibility.Internal,
                        CallingConvention = PInvokeCallingConvention.Cdecl
                    }))
                        _writer.WriteLine(line);
                    _writer.WriteLine();

                    // Fallback P/Invoke targeting the dylib's metadata accessor directly.
                    // Raw Swift mangled symbol — must pair with CallConvSwift.
                    // Declared (un-redirected) library on purpose: this arm is reached only from the
                    // catch around the wrapper-bound primary, i.e. exactly when the wrapper is
                    // missing, so trying the source's own native is the recovery it exists to do.
                    // Redirecting it to the wrapper would make both arms name the same library.
                    foreach (var line in MetadataWrapperEmitter.FormatSwiftAccessorImportLines(
                        _typeDatabase.GetDeclaredLibraryPath(_moduleDecl.Name), _structDecl.MetadataAccessor, "PInvoke_getMetadata_fallback", hasNewModifier: false, emissionContext: _emissionCtx, refusal: metadataRefusal))
                        _writer.WriteLine(line);
                    _writer.WriteLine();
                }
            }
            else
            {
                // Manual mode: existing CallConvSwift path
                _writer.WriteLine("static TypeMetadata ISwiftObject.GetTypeMetadata() => PInvoke_getMetadata();");
                _writer.WriteLine();

                foreach (var line in MetadataWrapperEmitter.FormatSwiftAccessorImportLines(
                    libPath, _structDecl.MetadataAccessor, "PInvoke_getMetadata", hasNewModifier: false, emissionContext: _emissionCtx, refusal: metadataRefusal))
                    _writer.WriteLine(line);
                _writer.WriteLine();
            }
        }

        /// <summary>
        /// Writes the NewFromPayload method for the struct.
        /// </summary>
        private void WriteNewFromPayloadFrozenStruct()
        {
            TypeRecord typeRecord = _typeDatabase.GetTypeRecordOrThrow(_structDecl.SwiftTypeName);
            if (MarshallingHelpers.IsFrozenStructProjectedAsClass(typeRecord))
            {
                // Constructor name uses _constructorName (may differ from _structDecl.Name if renamed).
                // Wrap the raw IntPtr in a SwiftHandle explicitly so the call resolves to the
                // private SwiftHandle-taking constructor. A raw-IntPtr payload constructor would
                // collide (CS0111) with — or be ambiguous (CS0121) against — a public single-arg
                // constructor whose parameter is itself IntPtr-shaped, e.g. a Swift `init(x: Int)`
                // projected as `(nint)` (nint IS IntPtr). The non-frozen-struct and class paths
                // already use this SwiftHandle indirection; this path must match.
                //
                // Copyable payload  -> InitializeWithCopy: the wrapper takes a fresh +1 and the wire
                //                      buffer keeps its own, which the seam then Destroys.
                // ~Copyable payload -> InitializeWithTake: a value-witness COPY of a non-copyable
                //                      value is __swift_cannot_copy_noncopyable_type, an
                //                      unconditional trap, so the only legal handoff is a move. The
                //                      wire buffer is left uninitialized (moved-from) and the
                //                      declared Move semantics keeps the seam from Destroying it —
                //                      a Destroy there would run the value's deinit a second time.
                var text = BuildNewFromPayloadProjectedAsClass(
                    _typeNameWithGenerics, _constructorName, IsNonCopyable);

                _writer.WriteLines(text);
                _writer.WriteLine();
            }
            else
            {
                var text = $$"""
                [global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]
                static ISwiftObject ISwiftObject.NewFromPayload(IntPtr handle)
                {
                    return *({{_typeNameWithGenerics}}*)handle;
                }
                """;

                _writer.WriteLines(text);
                _writer.WriteLine();
            }
        }

        /// <summary>
        /// Builds the <c>NewFromPayload</c> + payload constructor for a frozen struct projected as a
        /// class. The value witness the constructor calls is the whole ~Copyable question:
        /// <c>InitializeWithCopy</c> for a copyable payload (fresh <c>+1</c>, wire buffer keeps its
        /// own), <c>InitializeWithTake</c> for a <c>~Copyable</c> one — a value-witness copy of a
        /// non-copyable value is <c>__swift_cannot_copy_noncopyable_type</c>, an unconditional trap,
        /// so a move is the only legal handoff. The moved-from wire buffer must then NOT be
        /// value-witness Destroyed, which is what <see cref="PayloadConstructionSemantics.Move"/>
        /// declares and <see cref="SelectFrozenStructPayloadSemantics"/> selects from the same
        /// predicate. The payload is as wide as the <c>Buffer</c> when that is wider than the value
        /// (Swift's stride rounds its size up), since a by-value crossing reads the whole Buffer.
        /// </summary>
        internal static string BuildNewFromPayloadProjectedAsClass(
            string typeNameWithGenerics, string constructorName, bool isNonCopyable)
        {
            var initializeWitness = isNonCopyable ? "InitializeWithTake" : "InitializeWithCopy";
            return $$"""
            [global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]
            static ISwiftObject ISwiftObject.NewFromPayload(IntPtr handle)
            {
                var obj = new {{typeNameWithGenerics}}(new SwiftHandle(handle));
                Swift.Runtime.SwiftDisposeScope.TryRegister(obj);
                return obj;
            }

            unsafe {{constructorName}}(SwiftHandle handle)
            {
                var metadata = SwiftObjectHelper<{{typeNameWithGenerics}}>.GetTypeMetadata();
                IntPtr bufferPtr = (IntPtr)NativeMemory.Alloc(global::System.Math.Max(metadata.Size, (nuint)sizeof({{typeNameWithGenerics}}.Buffer)));
                metadata.ValueWitnessTable->{{initializeWitness}}((void*)bufferPtr, (void*)(IntPtr)handle, metadata);
                _payload = new SwiftSafeHandle<{{typeNameWithGenerics}}>(bufferPtr);
            }
            """;
        }

        /// <summary>
        /// Selects the declared <see cref="PayloadConstructionSemantics"/> for a frozen struct — the
        /// single authority the emitted declaration and the marshal seam's teardown both key off.
        /// Frozen-projected-as-class: <see cref="PayloadConstructionSemantics.Copy"/> normally,
        /// <see cref="PayloadConstructionSemantics.Move"/> for a <c>~Copyable</c> payload (constructed
        /// by <c>InitializeWithTake</c>, so the moved-from wire buffer must be freed without a
        /// value-witness Destroy). Frozen value-type projections stay
        /// <see cref="PayloadConstructionSemantics.Inline"/> — a <c>~Copyable</c> one never reaches
        /// here, being refused outright at emission.
        /// </summary>
        internal static PayloadConstructionSemantics SelectFrozenStructPayloadSemantics(
            TypeRecord typeRecord, bool isNonCopyable)
        {
            if (!MarshallingHelpers.IsFrozenStructProjectedAsClass(typeRecord))
                return PayloadConstructionSemantics.Inline;

            return isNonCopyable ? PayloadConstructionSemantics.Move : PayloadConstructionSemantics.Copy;
        }

        /// <summary>
        /// Writes the NewFromPayload method for the struct.
        /// </summary>
        private void WriteNewFromPayloadNonFrozenStruct()
        {
            // Wrap the raw IntPtr in a SwiftHandle explicitly so the call resolves to the
            // private SwiftHandle-taking constructor, avoiding CS0121 ambiguity against any
            // public single-arg constructor whose parameter accepts an implicit IntPtr conversion
            // (e.g. SwiftOptional<IntPtr> for non-bridged optional parameters).
            //
            // NewFromPayloadCore is factored out so the `_payloadSize` static initializer can
            // hand it to TypeMetadata.RegisterAndGetSize as the NewFromPayloadDispatcher factory.
            // This removes the NativeAOT reflection fallback for generic instantiations.
            var text = $$"""
            [global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]
            private static ISwiftObject NewFromPayloadCore(IntPtr handle)
            {
                var obj = new {{_typeNameWithGenerics}}(new SwiftHandle(handle));
                Swift.Runtime.SwiftDisposeScope.TryRegister(obj);
                return obj;
            }

            [global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]
            static ISwiftObject ISwiftObject.NewFromPayload(IntPtr handle) => NewFromPayloadCore(handle);
            """;

            _writer.WriteLines(text);
            _writer.WriteLine();

            EmitPrivateConstructor();
        }

        /// <summary>
        /// Writes the private constructor accepting a SwiftHandle.
        /// </summary>
        private void EmitPrivateConstructor()
        {
            var text = $$"""
            {{_constructorName}}(SwiftHandle handle)
            {
                _payload = new SwiftSafeHandle<{{_typeNameWithGenerics}}>(handle);
            }
            """;

            _writer.WriteLines(text);
            _writer.WriteLine();
        }

        /// <summary>
        /// Records this type for NativeAOT factory registration if it's non-generic.
        /// Generic types rely on constrained code paths for registration; the open-generic
        /// type definition is rooted via <see cref="ModuleEmissionContext.RecordOpenGenericISwiftObjectType"/>
        /// instead so the trimmer descriptor preserves its reflection metadata.
        /// Also records protocol conformance pairs for NativeAOT pre-registration.
        /// </summary>
        private void RecordTypeIfNonGeneric(PayloadConstructionSemantics semantics)
        {
            if (_emissionCtx == null)
                return;

            if (_structDecl.IsGeneric)
            {
                _emissionCtx.RecordOpenGenericISwiftObjectType(GenericTypeEmitter.GetSimpleTypeName(_typeNameWithGenerics), _structDecl.GenericParameters.Count);
                _emissionCtx.RecordOpenGenericPayloadSemantics(GenericTypeEmitter.GetSimpleTypeName(_typeNameWithGenerics), _structDecl.GenericParameters.Count, semantics);
                return;
            }

            var typeAvailability = AvailabilityHelpers.MergeAvailabilityFromAncestors(null, _structDecl);
            _emissionCtx.RecordSwiftObjectType(_typeNameWithGenerics, typeAvailability);
            _emissionCtx.RecordPayloadSemantics(_typeNameWithGenerics, semantics);
            foreach (var (protocolName, conformanceFloor) in ProtocolConformanceHelper.GetConformanceRegistrations(
                _structDecl.Conformances, _moduleDecl.Name, _typeNameWithGenerics, _typeDatabase, _moduleDecl.InferredConformanceFloors))
            {
                _emissionCtx.RecordConformance(_typeNameWithGenerics, protocolName, typeAvailability, conformanceFloor);
            }
        }

        /// <summary>
        /// Emits the explicit-interface <c>PayloadConstructionSemantics</c> property — the single
        /// declared source of truth (Finding 11) the marshal seam reads to balance Swift ARC and free
        /// the wire temporary correctly. Fully qualified so the generated body never collides with the
        /// like-named property in the emitting type's lookup scope.
        /// </summary>
        private void WritePayloadConstructionSemantics(PayloadConstructionSemantics semantics)
        {
            _writer.WriteLine(
                $"static global::Swift.Runtime.PayloadConstructionSemantics ISwiftObject.PayloadConstructionSemantics => global::Swift.Runtime.PayloadConstructionSemantics.{semantics};");
            _writer.WriteLine();
        }

        /// <summary>
        /// Writes the MarshalToSwift method for the struct.
        /// </summary>
        private void WriteMarshalToSwiftFrozenStruct()
        {
            TypeRecord typeRecord = _typeDatabase.GetTypeRecordOrThrow(_structDecl.SwiftTypeName);
            if (MarshallingHelpers.IsFrozenStructProjectedAsClass(typeRecord))
            {
                // Same SafeHandle-payload shape as the non-frozen lane — one body builder so the
                // ~Copyable move-out cannot be fixed on one lane and forgotten on the other.
                _writer.WriteLines(BuildMarshalToSwiftFromPayload(_typeNameWithGenerics, _constructorName, IsNonCopyable));
            }
            else
            {
                // Frozen value-type projection (a real C# struct, PayloadConstructionSemantics.Inline).
                // Unreachable for ~Copyable: a non-copyable frozen struct with no reference-bearing
                // field has no handle to guard, so the whole type is refused at emission
                // (FrozenStructHandler.HasNonCopyableValueProjection ->
                // SkipReason.NonCopyableValueProjection) and never emits a MarshalToSwift at all.
                // Every type that DOES reach this arm is Copyable, so InitializeWithCopy is sound.
                var text = $$"""
                [global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]
                unsafe int ISwiftObject.MarshalToSwift(ref Span<byte> swiftDestSpan)
                {
                    var metadata = SwiftObjectHelper<{{_typeNameWithGenerics}}>.GetTypeMetadata();
                    if ((int)metadata.Size > swiftDestSpan.Length)
                    {
                        throw new ArgumentException($"Span size does not match type size, Expected: {(int)metadata.Size}, Actual: {swiftDestSpan.Length}");
                    }
                    fixed (void* payload = &this)
                    fixed (void* swiftDest = swiftDestSpan)
                    {
                        metadata.ValueWitnessTable->InitializeWithCopy(swiftDest, payload, metadata);
                        return (int)metadata.Size;
                    }
                }
                """;

                _writer.WriteLines(text);
            }

            _writer.WriteLine();
        }

        /// <summary>
        /// Builds the <c>MarshalToSwift</c> body shared by the two SafeHandle-payload lanes — the
        /// non-frozen struct projection and the frozen-projected-as-class one. Both hand the payload
        /// buffer's value to Swift through the value witness table, and both must treat a
        /// <c>~Copyable</c> payload as a MOVE rather than a copy, so the code lives once.
        /// </summary>
        /// <remarks>
        /// Copyable payload: <c>InitializeWithCopy</c> — Swift gets an independent <c>+1</c> and the
        /// wrapper keeps owning its buffer.
        /// <para><c>~Copyable</c> payload: a value-witness copy is
        /// <c>__swift_cannot_copy_noncopyable_type</c>, an unconditional trap, so the value is taken
        /// (<c>InitializeWithTake</c>) into Swift's destination and the wrapper's handle is marked
        /// consumed. After the take the payload buffer is moved-from: the SafeHandle must free its
        /// storage without running a value-witness Destroy (exactly what <c>MarkConsumed</c> selects),
        /// or the value's deinit would run a second time. The consumed preflight in front mirrors the
        /// guard the generated members already carry, so marshalling an already-moved-out value fails
        /// fast instead of handing Swift uninitialized bytes.</para>
        /// </remarks>
        internal static string BuildMarshalToSwiftFromPayload(
            string typeNameWithGenerics, string constructorName, bool isNonCopyable)
        {
            if (!isNonCopyable)
            {
                return $$"""
                [global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]
                unsafe int ISwiftObject.MarshalToSwift(ref Span<byte> swiftDestSpan)
                {
                    var metadata = SwiftObjectHelper<{{typeNameWithGenerics}}>.GetTypeMetadata();
                    if ((int)metadata.Size > swiftDestSpan.Length)
                    {
                        throw new ArgumentException($"Span size does not match type size, Expected: {(int)metadata.Size}, Actual: {swiftDestSpan.Length}");
                    }
                    fixed (void* swiftDest = swiftDestSpan)
                    {
                        // Ensure that the instance is valid before making copy
                        bool success = false;
                        _payload.DangerousAddRef(ref success);
                        try
                        {
                            metadata.ValueWitnessTable->InitializeWithCopy(swiftDest, (void*)_payload.DangerousGetHandle(), metadata);
                            return (int)metadata.Size;
                        }
                        finally
                        {
                            if (success)
                                _payload.DangerousRelease();
                        }
                    }
                }
                """;
            }

            return $$"""
            [global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]
            unsafe int ISwiftObject.MarshalToSwift(ref Span<byte> swiftDestSpan)
            {
                var metadata = SwiftObjectHelper<{{typeNameWithGenerics}}>.GetTypeMetadata();
                if ((int)metadata.Size > swiftDestSpan.Length)
                {
                    throw new ArgumentException($"Span size does not match type size, Expected: {(int)metadata.Size}, Actual: {swiftDestSpan.Length}");
                }
                // A ~Copyable value cannot be copied out — marshalling it to Swift MOVES it, so a
                // value that was already moved out has nothing left to hand over.
                if (_payload.IsConsumed)
                    throw new global::System.ObjectDisposedException("{{constructorName}}", "This ~Copyable value was already consumed; further use is invalid.");
                fixed (void* swiftDest = swiftDestSpan)
                {
                    // Ensure that the instance is valid before moving out of it
                    bool success = false;
                    _payload.DangerousAddRef(ref success);
                    try
                    {
                        metadata.ValueWitnessTable->InitializeWithTake(swiftDest, (void*)_payload.DangerousGetHandle(), metadata);
                        // Ownership is Swift's now; the buffer is moved-from. Free the storage on
                        // Dispose but never value-witness Destroy it — that would deinit twice.
                        _payload.MarkConsumed();
                        return (int)metadata.Size;
                    }
                    finally
                    {
                        if (success)
                            _payload.DangerousRelease();
                    }
                }
            }
            """;
        }

        /// <summary>
        /// Writes the MarshalToSwift method for the struct.
        /// </summary>
        private void WriteMarshalToSwiftNonFrozenStruct()
        {
            var text = BuildMarshalToSwiftFromPayload(_typeNameWithGenerics, _constructorName, IsNonCopyable);

            _writer.WriteLines(text);
            _writer.WriteLine();
        }

        /// <summary>
        /// Writes the GetProtocolConformanceDescriptor method for the struct.
        /// </summary>
        /// <param name="pinvokeHelperContext">Optional P/Invoke helper context (unused, for API consistency).</param>
        private void WriteGetProtocolConformanceDescriptor(PInvokeHelperContext? pinvokeHelperContext)
        {
            WriteStaticConstructor();
            var libPath = _typeDatabase.GetLibraryPath(_moduleDecl.Name);
            // Note: LoadFromSymbol is a runtime call, not a DllImport, so no helper class needed
            var text = $$"""
            [global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]
            static ProtocolConformanceDescriptor ISwiftObject.GetProtocolConformanceDescriptor<TProtocol>()
                where TProtocol : class
            {
                if (!_protocolConformanceSymbols.TryGetValue(typeof(TProtocol), out var symbolName))
                {
                    // Closed-constrained existentials project to typed C# interfaces (e.g. ILabelledContainer<SwiftString>),
                    // but for a single-PAT conforming type the conformance dictionary is keyed on typeof(object) — so the
                    // typed lookup misses. Fall back to the object key for any generic-protocol lookup; if no object entry
                    // exists, the fallback is a no-op and the throw path runs.
                    if (!(typeof(TProtocol).IsGenericType && _protocolConformanceSymbols.TryGetValue(typeof(object), out symbolName)))
                    {
                        throw new SwiftRuntimeException($"Attempted to retrieve protocol conformance descriptor for type {{_structDecl.Name}} and protocol {typeof(TProtocol).Name}, but no conformance was found.");
                    }
                }

                return ProtocolConformanceDescriptor.LoadFromSymbol("{{libPath}}", symbolName);
            }
            """;

            _writer.WriteLines(text);
            _writer.WriteLine();
        }

        /// <summary>
        /// Writes the static constructor for the struct.
        /// For generic ISwiftObject types, also emits the eager-init pattern that mirrors
        /// SwiftArray.cs so NativeAOT (ILC) can statically reach SwiftObjectHelper&lt;Self&gt;.
        /// GetTypeMetadata for each closed instantiation. Without this, ILC's reachability
        /// analysis can't prove the explicit interface implementations are called and
        /// trims them, leaving generic wrappers like MeshBuffer&lt;T&gt; failing on device.
        /// </summary>
        private void WriteStaticConstructor()
        {
            bool isGeneric = _structDecl.IsGeneric;
            var eagerInitCallLine = isGeneric
                ? "    if (SwiftRuntimeInfo.IsNativeAotRuntime) { TryEagerInitialize(); }"
                : "";
            var eagerInitHelpers = isGeneric
                ? $$"""

                [global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]
                internal static bool TryEagerInitialize()
                {
                    try
                    {
                        NativeAotInitialize();
                        return true;
                    }
                    catch (global::System.Exception)
                    {
                        return false;
                    }
                }

                [global::System.Runtime.CompilerServices.MethodImpl(global::System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
                private static void NativeAotInitialize()
                {
                    _ = SwiftObjectHelper<{{_typeNameWithGenerics}}>.GetTypeMetadata();
                }
                """
                : "";

            // The BCL names here are global::-qualified because this block lands inside
            // `namespace <SwiftModule>`: a public Swift type whose projected name matches one
            // of them (a `Type` shadowing System.Type is the realistic case) would otherwise
            // capture the reference, and the resulting mismatch against `typeof(...)` breaks
            // every conforming type in the module rather than just the colliding one.
            var text = $$"""
            [global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]
            private static global::System.Collections.Generic.Dictionary<global::System.Type, string> _protocolConformanceSymbols;

            static {{_constructorName}}()
            {
                _protocolConformanceSymbols = new global::System.Collections.Generic.Dictionary<global::System.Type, string>
                {
                    {{GenerateGetProtocolConformanceDictionaryEntries()}}
                };
            {{eagerInitCallLine}}
            }{{eagerInitHelpers}}
            """;

            _writer.WriteLines(text);
            _writer.WriteLine();
        }

        /// <summary>
        /// Writes the IExistentialBoxable.BoxAsExistential1 implementation.
        /// Enables concrete types to be boxed into existential containers for protocol parameter passing.
        /// Only emits when the interface list includes IExistentialBoxable (controlled by caller).
        /// </summary>
        private void WriteBoxAsExistential1(bool emit = true)
        {
            if (!emit)
                return;

            var text = $$"""
            [global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]
            ExistentialContainer1 Swift.Runtime.IExistentialBoxable.BoxAsExistential1<TProtocol>()
                => ExistentialContainerFactory.Create<{{_typeNameWithGenerics}}, TProtocol>(this);
            """;

            _writer.WriteLines(text);
            _writer.WriteLine();
        }

        private string GenerateGetProtocolConformanceDictionaryEntries()
        {
            return ProtocolConformanceHelper.GenerateProtocolConformanceDictionaryEntries(
                _structDecl.Conformances,
                _moduleDecl.Name,
                _typeNameWithGenerics,
                _typeDatabase);
        }
    }

    /// <summary>
    /// Shared helpers for emitting the XML doc annotations and marker attributes that precede a type
    /// or member declaration.
    ///
    /// <para>Every <c>///</c> line of a declaration is written before any of its attributes. A doc
    /// comment only documents a declaration when it precedes the whole attribute list; one written
    /// after an attribute is attached to nothing, so the compiler drops it from the documentation file
    /// and reports CS1587, which fails a consumer's build under <c>TreatWarningsAsErrors</c>. The
    /// annotations here therefore come as separate remark and attribute halves, and the
    /// declaration-level entry points write all the remarks first.</para>
    /// </summary>
    internal static class TypeAnnotationHelper
    {
        /// <summary>
        /// Writes everything that precedes a type declaration's own line: the symbol-graph doc
        /// comment and the generated remarks first, then the availability, opaque-type, Sendable,
        /// <c>@MainActor</c> and IntelliSense-hiding attributes.
        /// </summary>
        /// <param name="opaqueSkippedCount">The number of Swift members that could not be projected
        /// when the type has none that could; null for a type with projectable members.</param>
        /// <param name="emitDisposalRemarks">Whether a type with projectable members carries the
        /// disposal remark (it does not apply to a frozen struct projected as a C# struct).</param>
        internal static void EmitTypeDeclarationPreamble(
            CSharpWriter csWriter, TypeDecl typeDecl, int? opaqueSkippedCount, bool emitDisposalRemarks)
        {
            var isSendable = IsSwiftSendable(typeDecl);

            XmlDocCommentEmitter.EmitDocComment(csWriter, typeDecl);
            if (opaqueSkippedCount is int skipped)
                EmitOpaqueTypeRemarks(csWriter, skipped);
            else if (emitDisposalRemarks)
                EmitDisposalRemarks(csWriter, typeDecl);
            if (isSendable)
                EmitSwiftSendableRemarks(csWriter);
            if (typeDecl.IsMainActorIsolated)
                EmitSwiftMainActorRemarks(csWriter);

            AvailabilityAttributeEmitter.EmitAvailabilityAttributes(csWriter, typeDecl, emitObsolete: true);
            if (opaqueSkippedCount is int opaqueCount)
                csWriter.WriteLine($"[global::Swift.OpaqueSwiftType({opaqueCount})]");
            if (isSendable)
                csWriter.WriteLine("[global::Swift.SwiftSendable]");
            if (typeDecl.IsMainActorIsolated)
                csWriter.WriteLine("[global::Swift.Runtime.SwiftMainActor]");
            if (SwiftDeclSpelling.HasUnderscoreSwiftName(typeDecl))
                csWriter.WriteLine("[global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]");
        }

        /// <summary>
        /// Emits disposal remarks as XML doc comments for types that wrap Swift objects.
        /// </summary>
        private static void EmitDisposalRemarks(CSharpWriter csWriter, TypeDecl typeDecl)
        {
            // If the symbol graph already provided remarks, skip to avoid duplication
            if (typeDecl.Documentation != null && !typeDecl.Documentation.IsEmpty
                && (typeDecl.Documentation.Remarks.Count > 0 || !string.IsNullOrWhiteSpace(typeDecl.Documentation.Throws)))
                return;

            if (typeDecl is ClassDecl)
            {
                // Classes use ARC-bridged SwiftClassHandle — disposal is optional.
                csWriter.WriteLine("/// <remarks>");
                csWriter.WriteLine("/// This type wraps a Swift class with automatic ARC bridging.");
                csWriter.WriteLine("/// Dispose() is available for deterministic cleanup but is not required.");
                csWriter.WriteLine("/// The GC finalizer handles ARC release automatically.");
                csWriter.WriteLine("/// </remarks>");
            }
            else
            {
                var swiftKind = typeDecl switch
                {
                    EnumDecl => "enum",
                    StructDecl => "struct",
                    _ => "type"
                };
                csWriter.WriteLine("/// <remarks>");
                csWriter.WriteLine($"/// This type wraps a Swift {swiftKind} and must be disposed explicitly.");
                csWriter.WriteLine("/// Use a 'using' block or call Dispose(). Failure to dispose may leak native memory.");
                csWriter.WriteLine("/// </remarks>");
            }
        }

        /// <summary>
        /// The Swift-Sendable remark that accompanies the <c>[SwiftSendable]</c> marker, written when
        /// the Swift type's conformance list contains <c>Swift.Sendable</c>. .NET has no native
        /// equivalent of Sendable, so the projection is purely informational, but losing the signal
        /// entirely forces consumers back into the swiftinterface to decide whether locking is needed.
        /// </summary>
        private static void EmitSwiftSendableRemarks(CSharpWriter csWriter)
        {
            csWriter.WriteLine("/// <remarks>");
            csWriter.WriteLine("/// The underlying Swift type conforms to <c>Sendable</c>; instances may be shared");
            csWriter.WriteLine("/// across .NET threads without external synchronization.");
            csWriter.WriteLine("/// </remarks>");
        }

        /// <summary>
        /// The <c>@MainActor</c> remark that accompanies the type-level <c>[SwiftMainActor]</c>
        /// marker. The isolation is a compile-time-only constraint on the Swift side (the
        /// <c>@_cdecl</c> wrapper carries <c>@MainActor</c>), so without this the requirement that
        /// members be called on the main thread is invisible to a C# consumer. The marker is purely
        /// informational; the per-member <c>MainActorGuard.AssertMainThread()</c> call enforces it at
        /// runtime in Debug builds.
        /// </summary>
        private static void EmitSwiftMainActorRemarks(CSharpWriter csWriter)
        {
            csWriter.WriteLine("/// <remarks>");
            csWriter.WriteLine("/// The underlying Swift type is <c>@MainActor</c>-isolated; its members must be");
            csWriter.WriteLine("/// called on the platform main thread.");
            csWriter.WriteLine("/// </remarks>");
        }

        /// <summary>
        /// The per-member <c>@MainActor</c> isolation <c>&lt;remarks&gt;</c> line. Surfaced on an
        /// individual member (in addition to any type-level attribute) so the main-thread requirement
        /// is visible on that member's IntelliSense. Emission only — the caller decides whether the
        /// member is isolated via <see cref="WrapperValidation.NeedsMainActorAnnotation"/> (the single
        /// isolation oracle). Write it with the member's other doc lines, before any of its attributes;
        /// <see cref="EmitSwiftMainActorMemberAttribute"/> writes the matching marker.
        /// </summary>
        internal static void EmitSwiftMainActorMemberRemarks(CSharpWriter csWriter)
        {
            csWriter.WriteLine("/// <remarks>");
            csWriter.WriteLine("/// Maps to a Swift <c>@MainActor</c>-isolated declaration; call on the platform main thread.");
            csWriter.WriteLine("/// </remarks>");
        }

        /// <summary>
        /// The per-member <c>[SwiftMainActor]</c> marker attribute, visible via reflection. Written
        /// with the member's attributes, after its doc lines (see
        /// <see cref="EmitSwiftMainActorMemberRemarks"/>).
        /// </summary>
        internal static void EmitSwiftMainActorMemberAttribute(CSharpWriter csWriter)
            => csWriter.WriteLine("[global::Swift.Runtime.SwiftMainActor]");

        /// <summary>
        /// Whether a member whose Swift wrapper is written <c>@MainActor</c> also surfaces that on its
        /// C# side. The same oracle the Swift wrapper emitters consult
        /// (<see cref="WrapperEmitterHelpers.EmitMainActorIfNeeded"/>), so the two sides cannot disagree.
        /// </summary>
        internal static bool NeedsMainActorSurfacing(BaseDecl? parentDecl, bool memberIsMainActorIsolated, bool memberIsNonisolated)
            => WrapperValidation.NeedsMainActorAnnotation(parentDecl, memberIsMainActorIsolated, memberIsNonisolated);

        /// <summary>
        /// The doc remark and <c>[SwiftMainActor]</c> marker of a main-actor member, for emitters that
        /// write no other doc lines or attributes of their own. Write it immediately before the member's
        /// signature.
        /// </summary>
        internal static void EmitMainActorMemberHeader(CSharpWriter csWriter, bool mainActor)
        {
            if (!mainActor)
                return;
            EmitSwiftMainActorMemberRemarks(csWriter);
            EmitSwiftMainActorMemberAttribute(csWriter);
        }

        /// <summary>
        /// The Debug-only main-thread guard of a main-actor member (compiled out in Release by its
        /// <c>[Conditional("DEBUG")]</c>). Write it as the first statement of the member's body.
        /// </summary>
        internal static void EmitMainActorGuard(CSharpWriter csWriter, bool mainActor)
        {
            if (mainActor)
                csWriter.WriteLine("global::Swift.Runtime.MainActorGuard.AssertMainThread();");
        }

        private static bool IsSwiftSendable(TypeDecl typeDecl)
        {
            // Sendable is one of the four marker protocols (Sendable / Copyable / Escapable /
            // SendableMetatype). Only Sendable carries the cross-thread guarantee — the other
            // three are about lifetime / move semantics and have no .NET analogue worth surfacing.
            var conformances = typeDecl switch
            {
                StructDecl s => s.Conformances,
                ClassDecl c => c.Conformances,
                EnumDecl e => e.Conformances,
                _ => null
            };
            if (conformances == null) return false;
            foreach (var c in conformances)
            {
                if (c.Protocol.Name == "Sendable") return true;
                if (c.Protocol.ModuleQualifiedName == "Swift.Sendable") return true;
            }
            return false;
        }

        /// <summary>
        /// The remark that accompanies the <c>[OpaqueSwiftType]</c> attribute on a type with zero
        /// projectable public members.
        /// </summary>
        private static void EmitOpaqueTypeRemarks(CSharpWriter csWriter, int skippedCount)
        {
            csWriter.WriteLine("/// <remarks>");
            csWriter.WriteLine($"/// This type has no projectable public members ({skippedCount} Swift member(s) could not be represented in C#).");
            csWriter.WriteLine("/// It can still be used as an opaque handle when passed to or returned from other Swift APIs.");
            csWriter.WriteLine("/// </remarks>");
        }
    }

    public class EqualityMethodsWriter
    {
        private readonly CSharpWriter _writer;
        private readonly StructDecl _structDecl;
        private readonly string _typeNameWithGenerics;
        private readonly bool _implementsEquatable;
        private readonly bool _implementsHashable;
        private readonly bool _isRefType;
        private readonly bool _hasExplicitEqualityOperator;
        private readonly bool _hasExplicitInequalityOperator;
        private readonly SwiftWriter? _swiftWriter;
        private readonly ModuleEmissionContext? _emissionContext;
        private readonly string? _wrapperLibraryName;

        public EqualityMethodsWriter(CSharpWriter csWriter, StructDecl structDecl, bool refType, string typeNameWithGenerics)
            : this(csWriter, structDecl, refType, typeNameWithGenerics, false, false, typeDatabase: null)
        {
        }

        public EqualityMethodsWriter(CSharpWriter csWriter, StructDecl structDecl, bool refType, string typeNameWithGenerics, bool hasExplicitEqualityOperator, bool hasExplicitInequalityOperator)
            : this(csWriter, structDecl, refType, typeNameWithGenerics, hasExplicitEqualityOperator, hasExplicitInequalityOperator, typeDatabase: null)
        {
        }

        public EqualityMethodsWriter(CSharpWriter csWriter, StructDecl structDecl, bool refType, string typeNameWithGenerics, bool hasExplicitEqualityOperator, bool hasExplicitInequalityOperator, ITypeDatabase? typeDatabase)
        {
            _writer = csWriter;
            _structDecl = structDecl;
            _typeNameWithGenerics = typeNameWithGenerics;

            // Filter Equatable / Hashable conformances through the conditional-witness gate so
            // generic types whose Swift conformance is conditional (e.g.
            // `extension Foo : Equatable where T : Equatable`) drop their typed equality / hash
            // surface. The ABI JSON does not preserve the where-clause; without this filter
            // the generated `Equals(T?)` / `GetHashCode()` would dispatch to a runtime
            // protocol-witness lookup that traps when the consumer instantiates with a
            // non-Equatable T.
            bool equatableUnconditional = EquatableConformanceHelper.IsConformanceUnconditionalForCSharp(
                _structDecl, typeDatabase, EquatableConformanceHelper.SwiftEquatableModuleQualifiedName);
            bool hashableUnconditional = EquatableConformanceHelper.IsConformanceUnconditionalForCSharp(
                _structDecl, typeDatabase, EquatableConformanceHelper.SwiftHashableModuleQualifiedName);

            _implementsEquatable = equatableUnconditional
                && _structDecl.Conformances.Any(c => c.Protocol.Name == "Equatable");
            // OptionSet and RawRepresentable imply Hashable in Swift — ABI may not list it explicitly.
            bool directlyDeclaredHashable = _structDecl.Conformances.Any(c =>
                c.Protocol.ModuleQualifiedName == "Swift.Hashable" ||
                (c.Protocol.Name == "Hashable" && string.IsNullOrEmpty(c.Protocol.Module)) ||
                c.Protocol.Name == "OptionSet" ||
                c.Protocol.Name == "RawRepresentable");
            // Require explicit Hashable conformance to route through SwiftHashable.GetHashCode.
            // Inferring Hashable from Equatable is unsafe even with synthesized `==`: Swift's
            // synthesized Equatable compares stored properties semantically (e.g., String
            // performs NFC-normalised value comparison), while the runtime's structural-byte
            // FNV-1a fallback hashes the marshalled bytes — equal values with reference-typed
            // fields (String, Array, class storage) can marshal to different bytes and produce
            // different hashes, breaking the Equals/GetHashCode contract. Equatable-only types
            // get the conservative `return 0;` stub from WriteHashCodeImplementation, which is
            // contract-correct (all values hash the same, lookups degrade to O(n)).
            _implementsHashable = hashableUnconditional && directlyDeclaredHashable;
            _isRefType = refType;
            _hasExplicitEqualityOperator = hasExplicitEqualityOperator;
            _hasExplicitInequalityOperator = hasExplicitInequalityOperator;
        }

        /// <summary>
        /// Constructor with Swift wrapper support. When swiftWriter and emissionContext are provided,
        /// emits @_cdecl equality wrappers instead of using SwiftEquatable.Equals (which uses
        /// CallConvSwift and crashes on NativeAOT).
        /// </summary>
        public EqualityMethodsWriter(CSharpWriter csWriter, StructDecl structDecl, bool refType, string typeNameWithGenerics, bool hasExplicitEqualityOperator, bool hasExplicitInequalityOperator, SwiftWriter? swiftWriter, ModuleEmissionContext? emissionContext, string? wrapperLibraryName, ITypeDatabase? typeDatabase = null)
            : this(csWriter, structDecl, refType, typeNameWithGenerics, hasExplicitEqualityOperator, hasExplicitInequalityOperator, typeDatabase)
        {
            _swiftWriter = swiftWriter;
            _emissionContext = emissionContext;
            _wrapperLibraryName = wrapperLibraryName;
        }

        /// <summary>
        /// Whether <see cref="WriteSwiftEquatableImplementation"/> writes the type's
        /// <c>Equals</c>/<c>GetHashCode</c> overrides (the type is unconditionally Equatable).
        /// </summary>
        public bool ImplementsEquatable => _implementsEquatable;

        public void WriteSwiftEquatableImplementation()
        {
            if (_implementsEquatable)
            {
                WriteSwiftEquatableImplementationWithSwiftEquals(_isRefType);
            }
            else
            {
                WriteDefaultEquatableImplementation();
            }
        }

        /// <summary>
        /// Gets the @_cdecl symbol name for an equality wrapper.
        /// </summary>
        private static string GetEqualitySymbolName(StructDecl structDecl)
        {
            var moduleName = structDecl.ModuleDecl?.Name ?? "Unknown";
            var safeTypeName = structDecl.Name.Replace(".", "_");
            var hash = EmitterUtility.DeterministicHash8(structDecl.MangledName ?? structDecl.Name);
            return $"SBW_{moduleName}_{safeTypeName}_eq_{hash}";
        }

        /// <summary>
        /// Emits a @_cdecl Swift wrapper for equality comparison and returns the symbol name.
        /// Returns null if wrapper emission is not available or not needed.
        /// </summary>
        private string? TryEmitSwiftEqualityWrapper()
        {
            if (_swiftWriter == null || _emissionContext == null || _wrapperLibraryName == null)
                return null;

            // Skip for generic types (wrapper can't be instantiated)
            if (_structDecl.GenericParameters.Count > 0)
                return null;

            // A module-internal struct (or one nested in an internal type) can't be named from
            // the separately-compiled wrapper module, so the @_cdecl wrapper below references
            // an unspellable qualified type, fails to compile, and is stripped — leaving the
            // C# PInvoke_eq pointing at a symbol nothing defines (SWIFTBIND108). Return null so
            // the C# equality surface falls back to SwiftEquatable.Equals instead, the same
            // guard the class equality path already applies.
            if (WrapperValidation.IsTypeOrEnclosingModuleInternal(_structDecl))
                return null;

            var symbolName = GetEqualitySymbolName(_structDecl);

            // equality helpers live in the shared `_equality` bucket (also written by ClassHandler and EnumHandler). One helper per struct type; symbol name from GetEqualitySymbolName is unique per type, so cross-emitter collisions in the bucket are impossible by construction.
            if (!_emissionContext.TryAddEqualityWrapperSymbol(symbolName, DeclIdFactory.ForType(_structDecl)))
                return symbolName; // Already emitted, return for C# P/Invoke

            var swiftTypeName = _structDecl.SwiftTypeName.ToString();

            // Use symbolName as Swift func name (unique per type via hash) to avoid
            // redeclaration errors when multiple types share the same simple name.
            // Add @MainActor when the type's == operator is actor-isolated (Swift 6 strict concurrency).
            bool needsMainActor = WrapperValidation.NeedsMainActorAnnotation(_structDecl, false);
            // Carry the floor of what `l == r` reaches (so retroactive Equatable conformances get the
            // operator's @available floor, not just the struct's), merged with any nested ancestor
            // availability and the conformance's inferred floor.
            var availability = EqualityAvailability.EqualityFloor(_structDecl);
            _swiftWriter.WriteLine();
            WrapperEmitterHelpers.EmitCdeclAnnotation(_swiftWriter, symbolName, needsMainActor, availability);
            _swiftWriter.WriteLines($$"""
            public func {{symbolName}}(_ lhs: Swift.UnsafeRawPointer, _ rhs: Swift.UnsafeRawPointer) -> Swift.UInt8 {
                let l = lhs.assumingMemoryBound(to: {{swiftTypeName}}.self).pointee
                let r = rhs.assumingMemoryBound(to: {{swiftTypeName}}.self).pointee
                return (l == r) ? 1 : 0
            }
            """);

            return symbolName;
        }

        /// <summary>
        /// Emits the C# P/Invoke declaration for the equality wrapper.
        /// </summary>
        private void EmitEqualityPInvoke(string symbolName)
        {
            _writer.WriteLines($$"""
            [global::System.Runtime.InteropServices.LibraryImport("{{_wrapperLibraryName}}", EntryPoint = "{{symbolName}}")]
            {{MarshallingHelpers.BoolPInvokeReturnAttribute}}
            private static partial bool PInvoke_eq(IntPtr lhs, IntPtr rhs);
            """);
            _writer.WriteLine();
        }

        private void WriteSwiftEquatableImplementationWithSwiftEquals(bool refType)
        {
            // Try to emit @_cdecl equality wrapper (avoids CallConvSwift which crashes on NativeAOT).
            // Only works for non-generic types with wrapper library support.
            var eqSymbol = TryEmitSwiftEqualityWrapper();
            if (eqSymbol != null)
            {
                EmitEqualityPInvoke(eqSymbol);
            }

            // Equality comparison expression — use @_cdecl P/Invoke if available.
            // Reference types (projected as class): extract pointer from Payload SafeHandle.
            // Value types (frozen struct as C# struct): take address via Unsafe.AsPointer in unsafe block.
            string equalsExpr(string lhs, string rhs)
            {
                if (eqSymbol == null) return $"Swift.Runtime.SwiftEquatable.Equals({lhs}, {rhs})";
                if (refType)
                    // _PInvoke_eq_pinned brackets DangerousAddRef/DangerousRelease around both
                    // SafeHandles so a concurrent GC finalization cannot free the Swift heap
                    // payload between Payload.DangerousGetHandle() and the Swift function entry.
                    return $"_PInvoke_eq_pinned({lhs}, {rhs})";
                // Value types: wrap in unsafe + use Unsafe.AsPointer to pass stack addresses
                return $"_PInvoke_eq_value(ref {lhs}, ref {rhs})";
            }
            // Every public Equals, == and != reaches the wrapper through one of the helpers below, so
            // the floor the wrapper is exported at is refused in the helper before the call and
            // advertised on each public member.
            var equalityFloor = eqSymbol != null ? EqualityAvailability.EqualityFloor(_structDecl) : null;
            // For value types, emit a helper that wraps the unsafe pointer extraction
            bool needsValueHelper = eqSymbol != null && !refType;
            if (needsValueHelper)
            {
                _writer.WriteLine($"private static unsafe bool _PInvoke_eq_value(ref {_typeNameWithGenerics} lhs, ref {_typeNameWithGenerics} rhs)");
                WriteEqualityGuardedBodyOpening(equalityFloor);
                _writer.WriteLines($$"""
                    return PInvoke_eq(
                        (IntPtr)global::System.Runtime.CompilerServices.Unsafe.AsPointer(ref lhs),
                        (IntPtr)global::System.Runtime.CompilerServices.Unsafe.AsPointer(ref rhs));
                }
                """);
                _writer.WriteLine();
            }
            // For reference types, emit a helper that pins both SafeHandles around the PInvoke.
            // Without the AddRef bracket, GC finalization of either side between the handle
            // access and Swift function entry can free the Swift heap object that the Swift
            // wrapper is about to dereference. The bracket gives the standard SafeHandle
            // GC-pinning guarantee that property getters already enforce.
            bool needsRefHelper = eqSymbol != null && refType;
            if (needsRefHelper)
            {
                _writer.WriteLine($"private static bool _PInvoke_eq_pinned({_typeNameWithGenerics} left, {_typeNameWithGenerics} right)");
                WriteEqualityGuardedBodyOpening(equalityFloor);
                _writer.WriteLines($$"""
                    bool _eqAddedLeft = false;
                    bool _eqAddedRight = false;
                    try
                    {
                        left.Payload.DangerousAddRef(ref _eqAddedLeft);
                        right.Payload.DangerousAddRef(ref _eqAddedRight);
                        return PInvoke_eq(left.Payload.DangerousGetHandle(), right.Payload.DangerousGetHandle());
                    }
                    finally
                    {
                        if (_eqAddedRight) right.Payload.DangerousRelease();
                        if (_eqAddedLeft) left.Payload.DangerousRelease();
                    }
                }
                """);
                _writer.WriteLine();
            }

            // Always write Equals and GetHashCode methods
            // Use simple name for is-check and error messages
            var hashCodeBody = _implementsHashable
                ? "return Swift.Runtime.SwiftHashable.GetHashCode(this);"
                : "return 0;";
            EqualityAvailability.EmitMemberAttributes(_writer, equalityFloor, _structDecl);
            _writer.WriteLines($$"""
            public override bool Equals(object? obj)
            {
                return obj is {{_typeNameWithGenerics}} other && {{equalsExpr("this", "other")}};
            }
            """);
            _writer.WriteLine();
            _writer.WriteLines($$"""
            public override int GetHashCode()
            {
                {{hashCodeBody}}
            }
            """);
            _writer.WriteLine();

            // Only write operator == if no explicit operator is defined
            // Use typeNameWithGenerics for operator parameters to fix CS0563/CS0305
            if (!_hasExplicitEqualityOperator)
            {
                EqualityAvailability.EmitMemberAttributes(_writer, equalityFloor, _structDecl);
                string equalityBody;
                if (refType)
                {
                    equalityBody = $$"""
                    public static bool operator ==({{_typeNameWithGenerics}}? left, {{_typeNameWithGenerics}}? right)
                    {
                        if (left is null) return right is null;
                        if (right is null) return false;
                        return {{equalsExpr("left", "right")}};
                    }
                    """;
                }
                else
                {
                    equalityBody = $$"""
                    public static bool operator ==({{_typeNameWithGenerics}} left, {{_typeNameWithGenerics}} right)
                    {
                        return {{equalsExpr("left", "right")}};
                    }
                    """;
                }
                _writer.WriteLines(equalityBody);
                _writer.WriteLine();
            }

            // Only write operator != if no explicit operator is defined
            if (!_hasExplicitInequalityOperator)
            {
                EqualityAvailability.EmitMemberAttributes(_writer, equalityFloor, _structDecl);
                string inequalityBody;
                if (refType)
                {
                    inequalityBody = $$"""
                    public static bool operator !=({{_typeNameWithGenerics}}? left, {{_typeNameWithGenerics}}? right)
                    {
                        if (left is null) return right is not null;
                        if (right is null) return true;
                        return !{{equalsExpr("left", "right")}};
                    }
                    """;
                }
                else
                {
                    inequalityBody = $$"""
                    public static bool operator !=({{_typeNameWithGenerics}} left, {{_typeNameWithGenerics}} right)
                    {
                        return !{{equalsExpr("left", "right")}};
                    }
                    """;
                }
                _writer.WriteLines(inequalityBody);
                _writer.WriteLine();
            }

            // Write the IEquatable<T>.Equals method - use typeNameWithGenerics
            var equatableEquals = $$"""
            public bool Equals({{_typeNameWithGenerics}}{{(refType == true ? "?" : "")}} other)
            {
                {{(refType == true ? "if (other is null) return false;\n            " : "")}}return {{equalsExpr("this", "other")}};
            }
            """;

            EqualityAvailability.EmitMemberAttributes(_writer, equalityFloor, _structDecl);
            _writer.WriteLines(equatableEquals);
            _writer.WriteLine();
        }

        /// <summary>
        /// Opens the body of an equality helper whose signature was just written: the brace, then the
        /// guard that refuses below <paramref name="equalityFloor"/> before the wrapper is reached.
        /// </summary>
        private void WriteEqualityGuardedBodyOpening(IReadOnlyList<AvailabilityAnnotation>? equalityFloor)
        {
            _writer.WriteLine("{");
            _writer.Indent++;
            AvailabilityAttributeEmitter.EmitRuntimeAvailabilityGuard(_writer, equalityFloor, $"{_structDecl.Name}.==");
            _writer.Indent--;
        }

        private void WriteDefaultEquatableImplementation()
        {
            // Non-Equatable types: no Equals/GetHashCode/operator overrides.
            // Classes inherit reference equality from object.
            // Structs projected as classes inherit reference equality from object.
            // Frozen structs projected as value types inherit reflection-based equality from ValueType.
        }
    }

    /// <summary>
    /// Static helper class for protocol conformance code generation shared across type handlers.
    /// </summary>
internal static class ProtocolConformanceHelper
{

    /// <summary>
    /// Builds the C# interface list for a concrete Swift type declaration.
    /// Includes ISwiftObject and supported protocol conformances.
    /// Enums with associated values are emitted as C# classes without Equals implementation,
    /// so they do not get the IEquatable interface.
    /// </summary>
    /// <param name="typeDecl">The type declaration to get interfaces for.</param>
    /// <param name="typeNameWithGenerics">The C# type name including generic parameters.</param>
    /// <param name="moduleName">The current module name.</param>
    /// <param name="typeDatabase">The type database for type lookups.</param>
    /// <param name="conformanceValidator">Optional validator to check if all protocol members can be emitted.</param>
    /// <returns>List of interface names the type should implement.</returns>
    public static List<string> GetImplementedInterfaces(
        TypeDecl typeDecl,
        string typeNameWithGenerics,
        string moduleName,
        ITypeDatabase typeDatabase,
        ProtocolConformanceValidator? conformanceValidator = null)
    {
        var interfaces = new List<string> { typeof(ISwiftObject).Name, nameof(IDisposable) };
        var emitted = new HashSet<string>(interfaces);

        // Classes, structs, and enums-as-class all participate in IEquatable<T>.
        // Enums with associated values are projected as C# classes that go through
        // the @_cdecl Swift equality wrapper just like reference-projected structs.
        bool canEmitEquatable = typeDecl is ClassDecl or StructDecl or EnumDecl;

        IEnumerable<TypeConformance> conformances = typeDecl switch
        {
            ClassDecl classDecl => classDecl.Conformances,
            StructDecl structDecl => structDecl.Conformances,
            EnumDecl enumDecl => enumDecl.Conformances,
            _ => Enumerable.Empty<TypeConformance>()
        };

        bool hasProtocolConformance = false;

        // A PAT is rejected by the interface gate but may still be rescued by the closed-generic
        // projection that runs after this loop, so its drop cannot be recorded here — the report
        // dedups per (type, protocol) with first write wins, and a row written now can never be
        // withdrawn. Park it, let the projection either surface the conformance or record its own
        // more specific verdict, and flush whatever is left over afterwards.
        var provisionalPatDrops = new Dictionary<string, ConformanceDrop>(StringComparer.Ordinal);
        var surfacedProtocols = new HashSet<string>(StringComparer.Ordinal);

        foreach (var conformance in conformances)
        {
            // Hashable is a marker interface (ISwiftHashable) for PWT lookup only — not a user-facing
            // C# interface. The conformance descriptor is still emitted via GenerateProtocolConformanceDictionaryEntries().
            if (conformance.Protocol.ModuleQualifiedName == "Swift.Hashable" || (conformance.Protocol.Name == "Hashable" && string.IsNullOrEmpty(conformance.Protocol.Module)))
                continue;

            // Special handling for Equatable: only emit for classes/structs with Equals implementation
            if (conformance.Protocol.ModuleQualifiedName == "Swift.Equatable")
            {
                if (!canEmitEquatable)
                    continue;

                if (!ShouldEmitConformanceInterface(conformance, moduleName, typeDatabase, out var equatableGateDrop))
                {
                    RecordOrParkConformanceDrop(
                        typeDecl, conformance, equatableGateDrop, provisionalPatDrops);
                    continue;
                }

                // Drop IEquatable<T> on generic types whose Equatable conformance can't be proven
                // unconditional via the type's generic-parameter constraints. Swift expresses these
                // through `extension Foo : Equatable where T : Equatable`, but the ABI JSON loses
                // the where clause. Emitting IEquatable<T> + the witness-bound P/Invoke
                // unconditionally crashes the Swift runtime when the consumer instantiates with a
                // non-Equatable T. See EquatableConformanceHelper for the refinement-walk rule.
                if (!EquatableConformanceHelper.IsConformanceUnconditionalForCSharp(
                        typeDecl, typeDatabase, "Swift.Equatable"))
                {
                    ReportCollector.RecordConformanceDropped(
                        typeDecl, conformance.Protocol.ModuleQualifiedName,
                        EquatableConformanceHelper.TryGetInterfaceCondition(
                            typeDecl, typeDatabase, "Swift.Equatable", out var equatableCondition)
                            ? $"the Swift conformance is declared only `{equatableCondition}` — emitting "
                              + "IEquatable<T> on the open generic type would bind a witness that traps "
                              + "when the consumer instantiates with an argument outside that condition"
                            : "the Swift conformance is conditional on a generic parameter being Equatable, "
                              + "which the ABI JSON does not carry — emitting IEquatable<T> unconditionally "
                              + "would bind a witness that traps when the consumer instantiates with a "
                              + "non-Equatable argument");
                    continue;
                }

                var iface = NameProvider.GetInterfaceName(conformance.Protocol.Name, typeNameWithGenerics, conformance.Protocol.Module, moduleName);
                if (emitted.Add(iface))
                {
                    interfaces.Add(iface);
                    hasProtocolConformance = true;
                }
            }
            else
            {
                // A coding marker on a generic type, as for IEquatable<T> above, whether named
                // directly or inherited through a refining protocol's interface: the ABI JSON loses
                // the `where T: Encodable` of a conditional conformance, and boxing an instantiation
                // whose argument does not conform would ask Swift for a witness table it cannot build.
                if (DropsUnprovenCodingConformance(typeDecl, conformance, typeDatabase))
                    continue;

                // The dictionary gate is broader than the interface gate — it lets
                // cross-module-with-members conformances through so the descriptor symbol
                // lands in _protocolConformanceSymbols (required by swift_getWitnessTable
                // at existential-box time). Track that so IExistentialBoxable is still
                // appended even when the C# interface side opts out.
                if (ShouldEmitConformanceDictionary(conformance, typeDatabase))
                    hasProtocolConformance = true;

                // All other protocol conformances: emit interface only when the stricter
                // gate accepts it (CS0535 protection for cross-module member stubs).
                if (!ShouldEmitConformanceInterface(conformance, moduleName, typeDatabase, out var interfaceGateDrop))
                {
                    RecordOrParkConformanceDrop(
                        typeDecl, conformance, interfaceGateDrop, provisionalPatDrops);
                    continue;
                }

                // Validate protocol can be fully implemented if validator is provided
                if (conformanceValidator != null)
                {
                    // Use ModuleQualifiedName for precision when same-name protocols exist
                    var protocolDecl = conformanceValidator.FindProtocol(conformance.Protocol.ModuleQualifiedName);

                    // Cross-module protocols (e.g., Swift.Equatable) return null from FindProtocol
                    // since they're not in moduleDecl.Protocols. These are handled above for Equatable.
                    // For other cross-module protocols, we trust ShouldEmitConformanceInterface already validated.
                    if (protocolDecl != null)
                    {
                        // Check if the protocol interface would actually be generated.
                        // If ALL non-static members reference unsupported modules (e.g., UIKit),
                        // the protocol handler won't emit the interface → CS0246.
                        if (!conformanceValidator.HasEmittableInterfaceMembers(protocolDecl))
                        {
                            ReportCollector.RecordConformanceDropped(
                                typeDecl, conformance.Protocol.ModuleQualifiedName,
                                "no interface is emitted for this protocol — none of its instance requirements " +
                                "could be projected to C#, so declaring the conformance would not compile");
                            continue;
                        }

                        // Same-module protocol - validate concrete type members
                        if (!conformanceValidator.CanFullyImplementProtocol(typeDecl, protocolDecl, out var conformanceGap))
                        {
                            ReportCollector.RecordConformanceDropped(
                                typeDecl, conformance.Protocol.ModuleQualifiedName, DescribeConformanceGap(conformanceGap));
                            continue;  // Skip interface if we can't fully implement it
                        }

                        // Self-requirement protocols produce generic interfaces (IFoo<TSelf>)
                        // The concrete type provides itself as the type argument
                        if (protocolDecl.HasSelfRequirement)
                        {
                            var resolvedSelfModule = ResolveProtocolEmissionModule(conformance, typeDatabase);
                            var baseName = NameProvider.GetInterfaceName(conformance.Protocol.Name,
                                typeNameWithGenerics, resolvedSelfModule, moduleName);
                            baseName = QualifyNestedProtocolInterface(baseName, conformance.Protocol);
                            var genericIface = $"{baseName}<{typeNameWithGenerics}>";
                            // Marked surfaced outside the emitted-set guard: a second conformance to
                            // the same protocol still ends up with the interface in the base list, and
                            // the parked-drop flush asks "is it there", not "did this line add it".
                            surfacedProtocols.Add(conformance.Protocol.ModuleQualifiedName);
                            if (emitted.Add(genericIface))
                            {
                                interfaces.Add(genericIface);
                                hasProtocolConformance = true;
                            }
                            continue;
                        }
                    }
                }

                var iface = ListedInterfaceName(conformance, typeNameWithGenerics, moduleName, typeDatabase);
                if (emitted.Add(iface))
                {
                    interfaces.Add(iface);
                    hasProtocolConformance = true;
                }
            }
        }

        // Closed-constrained PAT projection (Case 1: concrete-arg `any P<X>` nominal-assignability): when a conformer's PAT bindings are all
        // concrete (e.g. StringLabel: LabelledContainer where Label == String), emit the
        // closed generic interface in the implements list so consumers can pass
        // `new StringLabel(...)` where `ILabelledContainer<SwiftString>` is expected.
        // ShouldEmitConformanceInterface() above filters PATs out of the main loop, so without this
        // step the conformer would surface as IExistentialBoxable-only and the typed call
        // site would fail CS0029.
        //
        // Open PATs (e.g. GenericContainer<U>: LabelledContainer where Label == U) are
        // explicitly excluded by TryResolveClosedPatBindings — the closed interface depends
        // on a conformer-side type parameter and the typeof(object) PAT box still applies.
        //
        // Pairs with the typed-PAT runtime fallback at the boxing site (this file ~line 421)
        // and the multi-PAT guard below.
        if (conformanceValidator != null)
        {
            foreach (var conformance in conformances)
            {
                if (!typeDatabase.TryGetTypeRecord(conformance.Protocol, out var protoRecord))
                    continue;
                if (!protoRecord.Flags.HasFlag(TypeRecordFlags.HasAssociatedTypes))
                    continue;
                if (protoRecord.Kind != TypeRecordKind.Protocol)
                    continue;

                // Self-requirement protocols project to `IFoo<TSelf> where TSelf : IFoo<TSelf>`
                // (CRTP) — the associated types are folded into Self and don't appear in the
                // C# interface signature. Substituting an associated-type binding for TSelf
                // (e.g. `IHashFunction<SHA256Digest>` instead of `IHashFunction<SHA256>`)
                // produces CS0311 (TSelf constraint unsatisfiable) and CS0535 (missing protocol
                // method impls) on every CryptoKit hash function. The Self-requirement branch
                // in the main loop (~line 1006) already owns the correct emission for these
                // protocols, so the closed-PAT projection must yield to it.
                if (protoRecord.Flags.HasFlag(TypeRecordFlags.HasSelfRequirement))
                    continue;

                var protocolDecl = conformanceValidator.FindProtocol(conformance.Protocol.ModuleQualifiedName);
                if (protocolDecl == null)
                    continue;

                // Don't double-emit if Self-requirement path already covered this conformance,
                // or if HasEmittableInterfaceMembers/CanFullyImplementProtocol would reject it.
                if (!conformanceValidator.HasEmittableInterfaceMembers(protocolDecl))
                {
                    ReportCollector.RecordConformanceDropped(
                        typeDecl, conformance.Protocol.ModuleQualifiedName,
                        "no interface is emitted for this protocol — none of its instance requirements " +
                        "could be projected to C#, so declaring the conformance would not compile");
                    continue;
                }
                if (!conformanceValidator.CanFullyImplementProtocol(typeDecl, protocolDecl, out var conformanceGap))
                {
                    ReportCollector.RecordConformanceDropped(
                        typeDecl, conformance.Protocol.ModuleQualifiedName, DescribeConformanceGap(conformanceGap));
                    continue;
                }

                if (!conformanceValidator.TryResolveClosedPatBindings(typeDecl, protocolDecl, out var bindings))
                {
                    // The last chance to surface this conformance, and it declined. Its sibling gates
                    // above both report; leaving this one silent was what made an open PAT binding the
                    // single unexplained way a conformance could disappear.
                    ReportCollector.RecordConformanceDropped(
                        typeDecl, conformance.Protocol.ModuleQualifiedName,
                        "at least one of the protocol's associated types is not bound to a concrete "
                        + "type by this conformance — it resolves to a type parameter of the conforming "
                        + "type, so the closed generic interface cannot be named in the base list",
                        SkipReason.ConformanceProtocolHasAssociatedTypes);
                    continue;
                }

                // The closed interface carries the refined coding marker as well.
                if (DropsUnprovenCodingConformance(typeDecl, conformance, typeDatabase))
                    continue;

                var resolvedModule = ResolveProtocolEmissionModule(conformance, typeDatabase);
                var baseName = NameProvider.GetInterfaceName(
                    conformance.Protocol.Name, typeNameWithGenerics, resolvedModule, moduleName);
                baseName = QualifyNestedProtocolInterface(baseName, conformance.Protocol);
                var closedIface = $"{baseName}<{string.Join(", ", bindings)}>";
                surfacedProtocols.Add(conformance.Protocol.ModuleQualifiedName);
                if (emitted.Add(closedIface))
                {
                    interfaces.Add(closedIface);
                    hasProtocolConformance = true;
                }
            }
        }

        // Everything the projection neither surfaced nor explained more precisely is a genuine loss.
        // The dedup in the collector makes this a no-op for the pairs the loop above already recorded.
        foreach (var (protocolName, patDrop) in provisionalPatDrops)
        {
            if (surfacedProtocols.Contains(protocolName))
                continue;
            ReportCollector.RecordConformanceDropped(
                typeDecl, protocolName, patDrop.Details, patDrop.Reason);
        }

        // PAT conformances: the generic interface (e.g., ITaggedAssociator<TSelf>) can't be
        // referenced without type arguments, so we don't add it to the interface list. But we
        // still need IExistentialBoxable so the concrete type can be boxed when passed through
        // an 'object' parameter (the PAT fallback from ExistentialHandler.GetPublicExistentialType).
        //
        // Multi-PAT guard: if a type conforms to multiple PAT protocols, the typeof(object)
        // dictionary key is ambiguous — we can't know which protocol the call site intended.
        // Rather than silently selecting the wrong witness table (which would pass the wrong
        // PWT into Swift and produce bad dispatch or a crash), we skip the PAT boxing path
        // entirely for multi-PAT conformers. They fall back to the pre-fix InvalidCastException,
        // which is a clear failure rather than silent corruption.
        if (!hasProtocolConformance && CountPatConformances(conformances, typeDatabase) == 1)
        {
            hasProtocolConformance = true;
        }

        // Add IExistentialBoxable if any protocol conformances were emitted.
        // This enables concrete types to be passed where protocol existentials are expected
        // (e.g., passing ECB where 'any BlockMode' is needed) via ExistentialContainerFactory.GetOrCreate.
        if (hasProtocolConformance)
            interfaces.Add("Swift.Runtime.IExistentialBoxable");

        // AsyncSequence → IAsyncEnumerable<TElement> adoption. Without this,
        // `await foreach (var x in seq)` fails to compile for every Swift type
        // that conforms to AsyncSequence (StoreKit Transactions, MusicKit
        // MusicSubscription.Updates, async event streams, ...). The
        // GetAsyncEnumerator method body is emitted by the corresponding type
        // handler — adding the interface here keeps interface declaration and
        // member emission in sync.
        var asyncSeq = new AsyncSequenceHandler(
            typeDatabase, typeDecl.SwiftTypeName?.Module ?? typeDecl.ModuleDecl?.Name);
        if (AsyncSequenceHandler.IsAsyncSequence(typeDecl) &&
            asyncSeq.TryResolveElementCSharpType(typeDecl, out var elementCSharpType))
        {
            var ifaceName = $"global::System.Collections.Generic.IAsyncEnumerable<{elementCSharpType}>";
            if (emitted.Add(ifaceName))
                interfaces.Add(ifaceName);
        }

        return interfaces;
    }

        /// <summary>
        /// Returns the C# interface set already implemented by a cross-module class parent and
        /// its ancestors. Walks <see cref="TypeRecord.SuperclassTypeName"/> via the type database
        /// (cycle-guarded) and projects each conformance through <see cref="NameProvider.GetInterfaceName"/>
        /// so the same dedup vocabulary applies as the same-module path. Used by
        /// <c>ClassHandler</c> to filter the derived class's interface declaration list and avoid
        /// re-listing protocols the parent already exposes (e.g. <c>IRealityCoordinateSpace</c>
        /// shared by every <c>Entity</c> subclass).
        /// </summary>
        public static HashSet<string> GetCrossModuleInheritedInterfaces(
            TypeRecord parentRecord,
            ITypeDatabase typeDatabase,
            string currentModuleName = "")
        {
            var result = new HashSet<string>(StringComparer.Ordinal);
            var visited = new HashSet<string>(StringComparer.Ordinal);
            var current = parentRecord;
            while (current != null && visited.Add(current.SwiftTypeName.ModuleQualifiedName))
            {
                var parentName = current.CSharpTypeName.FullyQualifiedName;
                var conformances = current.ProtocolConformances;
                if (conformances != null)
                {
                    foreach (var protocolName in conformances)
                    {
                        // Hashable is a marker interface (ISwiftHashable) for PWT lookup, not a
                        // user-facing C# interface — never appears in the derived class's list.
                        if (protocolName.ModuleQualifiedName == "Swift.Hashable" ||
                            (protocolName.Name == "Hashable" && string.IsNullOrEmpty(protocolName.Module)))
                            continue;

                        // Equatable is special-cased to IEquatable<T>: the parent's instantiation is
                        // IEquatable<ParentType>, distinct from the derived class's IEquatable<DerivedType>,
                        // so we only filter the parent's exact instantiation.
                        var resolvedProtocolModule = ResolveProtocolEmissionModule(protocolName, typeDatabase);
                        var iface = NameProvider.GetInterfaceName(protocolName.Name, parentName, resolvedProtocolModule, currentModuleName);
                        iface = QualifyNestedProtocolInterface(iface, protocolName);
                        result.Add(iface);
                    }
                }

                // Walk to the parent's superclass via the type database. Older module-DB XMLs that
                // predate ProtocolConformances or SuperclassTypeName fail the gates here and the
                // walk simply terminates — we lose some dedup precision but still produce valid C#.
                if (current.SuperclassTypeName == null) break;
                if (!typeDatabase.TryGetTypeRecord(current.SuperclassTypeName, out var grandparent)) break;
                if (grandparent.Kind != TypeRecordKind.Class) break;
                current = grandparent;
            }

            // The parent assembly's binding emitted IExistentialBoxable when its conformance list
            // was non-empty. Mirror that here so the derived class doesn't re-declare it.
            if (result.Count > 0)
                result.Add("Swift.Runtime.IExistentialBoxable");

            return result;
        }

        /// <summary>
        /// Generates the dictionary entries for GetProtocolConformanceDescriptor implementation.
        /// </summary>
        /// <param name="conformances">The conformances to process.</param>
        /// <param name="moduleName">The current module name.</param>
        /// <param name="typeName">The name of the type implementing the conformances.</param>
        /// <param name="typeDatabase">The type database for protocol lookups.</param>
        /// <returns>A comma-separated string of dictionary entries.</returns>
    public static string GenerateProtocolConformanceDictionaryEntries(
        IEnumerable<TypeConformance> conformances,
        string moduleName,
        string typeName,
        ITypeDatabase typeDatabase)
        {
            var entries = new List<string>();

        foreach (var conformance in conformances)
        {
            // Dictionary entries don't need C# stubs — only the conformance descriptor
            // symbol for swift_getWitnessTable. A cross-module-with-members conformance
            // (e.g. RealityFoundation.AnchorEntity : RealityFoundation.HasAnchoring whose
            // mangled name umbrella-encodes the module as RealityKit) must still appear in
            // _protocolConformanceSymbols so the existential box can resolve at runtime.
            if (!ShouldEmitConformanceDictionary(conformance, typeDatabase))
                continue;

            // Skip Self-requirement protocols — no proxy, no EveryProtocol, no runtime PWT lookup.
            // EXCEPTIONS: the two stdlib protocols the runtime itself looks up by interface key.
            // Swift.Hashable is consumed by SwiftHashable.GetHashCode (keyed on
            // typeof(ISwiftHashable)); without the entry the lookup falls back to a structural
            // FNV hash over marshalled bytes, which is wrong for SafeHandle-backed reference
            // types. Swift.Equatable is consumed by SwiftEquatable.Equals (keyed on
            // typeof(IEquatable<T>)), which is the C# equality path for every type that gets no
            // per-type @_cdecl == wrapper — generic types above all, whose wrapper cannot be
            // instantiated without the type argument. Without the entry `a == b` throws.
            if (IsRuntimeLookedUpSelfRequirementProtocol(conformance) is false &&
                typeDatabase.TryGetTypeRecord(conformance.Protocol, out var protoRecord) &&
                protoRecord.Flags.HasFlag(TypeRecordFlags.HasSelfRequirement))
                continue;

            var resolvedProtocolModule = ResolveProtocolEmissionModule(conformance, typeDatabase);
            var protocol = NameProvider.GetInterfaceName(conformance.Protocol.Name, typeName, resolvedProtocolModule, moduleName);
            protocol = QualifyNestedProtocolInterface(protocol, conformance.Protocol);
            var protocolConformanceSymbol = conformance.ProtocolConformanceDescriptor;

            // Skip empty conformance symbols — an empty string would crash at runtime
            // via LoadFromSymbol("lib", ""). This can happen when an inherited conformance's
            // symbol lives under the base class's TBD entry and is not found for the derived class.
            if (string.IsNullOrEmpty(protocolConformanceSymbol))
                continue;

                entries.Add($"{{typeof({protocol}), \"{protocolConformanceSymbol}\"}}");
            }

        // PAT conformances: keyed on typeof(object) because ExistentialHandler lowers
        // PAT protocol parameters to the literal 'object' C# type, so BoxAsExistential1
        // is called with TProtocol=object and the dictionary lookup uses typeof(object).
        // Skipped for multi-PAT types where the key is ambiguous (see GetImplementedInterfaces).
        if (CountPatConformances(conformances, typeDatabase) == 1)
        {
            foreach (var conformance in conformances)
            {
                if (!typeDatabase.TryGetTypeRecord(conformance.Protocol, out var patRecord))
                    continue;
                if (patRecord.Kind != TypeRecordKind.Protocol)
                    continue;
                if (!patRecord.Flags.HasFlag(TypeRecordFlags.HasAssociatedTypes))
                    continue;
                if (string.IsNullOrEmpty(conformance.ProtocolConformanceDescriptor))
                    continue;
                entries.Add($"{{typeof(object), \"{conformance.ProtocolConformanceDescriptor}\"}}");
                break;
            }
        }

        return string.Join(",\n", entries);
    }

    private static bool IsStdlibProtocol(TypeConformance conformance, string name)
        => conformance.Protocol.ModuleQualifiedName == "Swift." + name
            || (conformance.Protocol.Name == name && string.IsNullOrEmpty(conformance.Protocol.Module));

    /// <summary>
    /// Self-requirement protocols whose witness table the runtime looks up through the
    /// conformance dictionary anyway: Hashable (SwiftHashable, SwiftSet, SwiftDictionary)
    /// and Equatable (SwiftEquatable.Equals).
    /// </summary>
    private static bool IsRuntimeLookedUpSelfRequirementProtocol(TypeConformance conformance)
        => IsStdlibProtocol(conformance, "Hashable") || IsStdlibProtocol(conformance, "Equatable");

    /// <summary>
    /// Returns the list of C# protocol interface names for a type's conformances,
    /// using the same filtering as GenerateProtocolConformanceDictionaryEntries — except
    /// Equatable, which stays a lazy dictionary lookup (see the comment at its exclusion).
    /// Used by NativeAOT factory registration to pre-register conformance factories.
    /// </summary>
    public static List<string> GetConformanceProtocolNames(
        IEnumerable<TypeConformance> conformances,
        string moduleName,
        string typeName,
        ITypeDatabase typeDatabase)
        => GetConformanceRegistrations(conformances, moduleName, typeName, typeDatabase, null)
            .Select(r => r.ProtocolName).ToList();

    /// <summary>
    /// <see cref="GetConformanceProtocolNames"/> with each conformance's own floor: the floor
    /// <see cref="OsSymbolFloorInference"/> inferred for a conformance the inventory's OS does not ship
    /// (keyed in <paramref name="conformanceFloors"/> by its descriptor), else null.
    /// </summary>
    public static List<(string ProtocolName, IReadOnlyList<AvailabilityAnnotation>? ConformanceFloor)> GetConformanceRegistrations(
        IEnumerable<TypeConformance> conformances,
        string moduleName,
        string typeName,
        ITypeDatabase typeDatabase,
        IReadOnlyDictionary<string, IReadOnlyList<AvailabilityAnnotation>>? conformanceFloors)
    {
        var names = new List<(string ProtocolName, IReadOnlyList<AvailabilityAnnotation>? ConformanceFloor)>();
        foreach (var conformance in conformances)
        {
            // Pair with GenerateProtocolConformanceDictionaryEntries — registration uses the
            // dictionary-level gate so a cross-module-with-members descriptor entry gets a
            // matching factory pre-registration on NativeAOT.
            if (!ShouldEmitConformanceDictionary(conformance, typeDatabase))
                continue;
            // Mirror GenerateProtocolConformanceDictionaryEntries: skip Self-requirement
            // protocols EXCEPT Swift.Hashable. Hashable's witness table is consumed at
            // runtime by SwiftSet/SwiftDictionary (and SwiftHashable.GetHashCode) via a
            // PWT lookup keyed on typeof(ISwiftHashable). Reference (class) Hashable
            // conformances resolve to a Hashable record that carries HasSelfRequirement
            // (Hashable: Equatable), so without this exception they would be dropped from
            // module-init pre-registration — leaving Set<ClassType>/[ClassKey: V] to fall
            // back to AOT-incompatible reflection on NativeAOT. The conformance dictionary
            // already keeps the entry via the same exception; this keeps the two consistent.
            //
            // Equatable is deliberately NOT pre-registered even though the dictionary carries
            // it: only types without a per-type @_cdecl == wrapper ever look it up, and nearly
            // all of those are generic (which never reach this registration). Eagerly
            // resolving a witness table for every non-generic Equatable type at module init
            // would cost startup time for a lookup the wrapper makes unnecessary.
            bool isHashable = IsStdlibProtocol(conformance, "Hashable");
            if (typeDatabase.TryGetTypeRecord(conformance.Protocol, out var protoRecord) &&
                protoRecord.Flags.HasFlag(TypeRecordFlags.HasSelfRequirement) &&
                !isHashable)
                continue;
            if (string.IsNullOrEmpty(conformance.ProtocolConformanceDescriptor))
                continue;
            var resolvedConformanceModule = ResolveProtocolEmissionModule(conformance, typeDatabase);
            var ifaceName = NameProvider.GetInterfaceName(conformance.Protocol.Name, typeName, resolvedConformanceModule, moduleName);
            ifaceName = QualifyNestedProtocolInterface(ifaceName, conformance.Protocol);
            names.Add((ifaceName,
                conformanceFloors is not null
                && conformanceFloors.TryGetValue(conformance.ProtocolConformanceDescriptor, out var floor) ? floor : null));
        }

        // PAT conformances: register with "object" name to match the typeof(object) dictionary key.
        // Skipped for multi-PAT types where the key is ambiguous (see GetImplementedInterfaces).
        if (CountPatConformances(conformances, typeDatabase) == 1)
        {
            var pat = conformances.Where(c => IsPatConformance(c, typeDatabase)).Select(c => c.ProtocolConformanceDescriptor).FirstOrDefault();
            names.Add(("object",
                conformanceFloors is not null && pat is not null
                && conformanceFloors.TryGetValue(pat, out var patFloor) ? patFloor : null));
        }

        return names;
    }

    /// <summary>
    /// Counts how many PAT (Protocol with Associated Types) conformances a type has
    /// that could be boxed via the typeof(object) dictionary key. Used to guard against
    /// multi-PAT ambiguity: when count > 1, the typeof(object) key can't disambiguate
    /// which protocol's witness table to use, so PAT boxing is skipped entirely.
    /// </summary>
    private static bool IsPatConformance(TypeConformance conformance, ITypeDatabase typeDatabase) =>
        typeDatabase.TryGetTypeRecord(conformance.Protocol, out var record)
        && record.Kind == TypeRecordKind.Protocol
        && record.Flags.HasFlag(TypeRecordFlags.HasAssociatedTypes)
        && !string.IsNullOrEmpty(conformance.ProtocolConformanceDescriptor);

    private static int CountPatConformances(IEnumerable<TypeConformance> conformances, ITypeDatabase typeDatabase)
    {
        int count = 0;
        foreach (var conformance in conformances)
        {
            if (!IsPatConformance(conformance, typeDatabase))
                continue;
            count++;
            if (count > 1)
                break; // No need to keep counting
        }
        return count;
    }

    /// <summary>
    /// Returns the module name to use when emitting a protocol's C# interface reference.
    /// Apple's `@_exported import` umbrellas (e.g. RealityKit re-exporting RealityFoundation)
    /// cause the protocol's mangled name to encode the umbrella module, so
    /// <c>conformance.Protocol.Module</c> reads as the umbrella ("RealityKit") rather than the
    /// declaring module ("RealityFoundation"). The TypeDatabase's umbrella fallback resolves
    /// the lookup to the source module's record, whose <see cref="CSharpTypeName.Namespace"/>
    /// is what the rest of the emitter (classes, structs, enums) already qualifies with.
    /// Mirroring that here keeps the inheritance list consistent with member type references.
    /// </summary>
    internal static string ResolveProtocolEmissionModule(TypeConformance conformance, ITypeDatabase typeDatabase)
        => ResolveProtocolEmissionModule(conformance.Protocol, typeDatabase);

    /// <summary>
    /// Overload for any code path that names a protocol via a <see cref="SwiftTypeName"/>
    /// (generic parameter constraints, witness-table lookups, existential lists). Same
    /// umbrella-fallback semantics as the <see cref="TypeConformance"/> variant.
    /// </summary>
    internal static string ResolveProtocolEmissionModule(SwiftTypeName protocolTypeName, ITypeDatabase typeDatabase)
    {
        if (typeDatabase.TryGetTypeRecord(protocolTypeName, out var record))
        {
            var ns = record.CSharpTypeName.Namespace;
            if (!string.IsNullOrEmpty(ns))
                return ns;
        }
        return protocolTypeName.Module;
    }

    /// <summary>
    /// The base-list spelling of a non-generic conformance's interface, as
    /// <see cref="GetImplementedInterfaces"/> writes it. Shared with the emitters that must find a
    /// listed interface again after the base list is final.
    /// </summary>
    internal static string ListedInterfaceName(
        TypeConformance conformance, string typeNameWithGenerics, string moduleName, ITypeDatabase typeDatabase)
    {
        var resolvedModule = ResolveProtocolEmissionModule(conformance, typeDatabase);
        var iface = NameProvider.GetInterfaceName(conformance.Protocol.Name, typeNameWithGenerics, resolvedModule, moduleName);
        return QualifyNestedProtocolInterface(iface, conformance.Protocol);
    }

    /// <summary>
    /// Prepends the nested-parent type path (e.g. "AssistantSchemas.") onto an
    /// already-I-prefixed interface name when the protocol is nested inside one
    /// or more parent types under its declaring module. Nested protocols emit
    /// inside their parent's C# namespace facade or nested class scope, so a
    /// bare <c>IFoo</c> reference from a sibling type scope (e.g. a singular
    /// umbrella struct that mirrors the plural namespace facade in AppIntents
    /// 0.12 <c>AssistantSchemas</c>) is unresolvable. Returns the original
    /// name unchanged for non-nested protocols.
    /// </summary>
    internal static string QualifyNestedProtocolInterface(string ifaceName, SwiftTypeName protocolTypeName)
    {
        // ModuleQualifiedName parts: Module . [Parent...] . ProtocolLeaf
        // A nested protocol has 3+ parts; the middle ones are the parent type names.
        var parts = protocolTypeName.ModuleQualifiedName.Split('.');
        if (parts.Length < 3)
            return ifaceName;
        var parentPrefix = string.Join(".", parts.Skip(1).Take(parts.Length - 2));
        // `ifaceName` may already be cross-module qualified by NameProvider
        // (e.g. "OtherModule.IFoo"). The parent type prefix must sit BETWEEN
        // the module namespace and the leaf interface name — prepending the
        // whole string would produce "Parent.OtherModule.IFoo" which is
        // unresolvable. Bare names (no dot) take the prefix at the front.
        var lastDot = ifaceName.LastIndexOf('.');
        if (lastDot < 0)
            return $"{parentPrefix}.{ifaceName}";
        return $"{ifaceName.Substring(0, lastDot)}.{parentPrefix}.{ifaceName.Substring(lastDot + 1)}";
    }

    /// <summary>
    /// Routes a gate's verdict on a dropped conformance: reports it immediately, or parks it when a
    /// later pass may still surface the conformance or reach a more specific verdict on it.
    /// <para>
    /// Only the associated-type drop is provisional. The report deduplicates per (type, protocol)
    /// with first write wins, so a row written before the closed-generic PAT projection has run would
    /// stand even when that projection goes on to emit the interface — a drop that never happened,
    /// which is worse than the silence this whole path replaces.
    /// </para>
    /// </summary>
    private static void RecordOrParkConformanceDrop(
        TypeDecl typeDecl,
        TypeConformance conformance,
        ConformanceDrop? drop,
        Dictionary<string, ConformanceDrop> provisionalPatDrops)
    {
        if (drop is not { } verdict)
            return;

        var protocolName = conformance.Protocol.ModuleQualifiedName;
        if (verdict.Reason == SkipReason.ConformanceProtocolHasAssociatedTypes)
        {
            provisionalPatDrops[protocolName] = verdict;
            return;
        }

        ReportCollector.RecordConformanceDropped(
            typeDecl, protocolName, verdict.Details, verdict.Reason, verdict.Workaround);
    }

    /// <summary>
    /// A conformance the emitter declined to surface, carried out of the gate with the taxonomy row
    /// it reports under. The reason travels WITH the sentence because conformances are dropped for
    /// causes that share nothing but their effect — a protocol the run never loaded is a
    /// configuration input, an unbound associated type is a projection limit, an unimplementable
    /// requirement is a capability gap — and each earns a different recommended action.
    /// </summary>
    /// <param name="Workaround">The row's recommended action when the reason's general one would
    /// mislead for this protocol; null takes <see cref="WorkaroundRecommendations"/>'s.</param>
    internal readonly record struct ConformanceDrop(SkipReason Reason, string Details, string? Workaround = null);

    /// <summary>
    /// The Foundation error-bridging protocols and their requirements. No C# interface projects these
    /// protocols, so a conformance to one never reaches the C# base list, but a type that declares a
    /// requirement (an <c>errorDescription</c>, a static <c>errorDomain</c>) gets it bound like any other
    /// property. The report row for such a drop says exactly that instead of the not-in-the-database
    /// wording, whose remedy (another module's database) does not exist for a Foundation protocol. It
    /// names the Swift requirements, not C# members: a member's C# name can move off the plain
    /// PascalCase form (a nested type of the same name, for one), and the row is written before it is
    /// emitted.
    /// </summary>
    private static readonly IReadOnlyDictionary<string, string[]> s_foundationErrorProtocols =
        new Dictionary<string, string[]>(StringComparer.Ordinal)
        {
            ["LocalizedError"] = new[] { "errorDescription", "failureReason", "recoverySuggestion", "helpAnchor" },
            ["CustomNSError"] = new[] { "errorDomain", "errorCode", "errorUserInfo" },
        };

    /// <summary>
    /// The report row for a conformance to a Foundation error protocol, which has no C# interface, or
    /// null when <paramref name="protocol"/> is not one.
    /// </summary>
    internal static ConformanceDrop? FoundationErrorProtocolDrop(SwiftTypeName protocol)
    {
        if (protocol.Module != "Foundation")
            return null;
        if (!s_foundationErrorProtocols.TryGetValue(protocol.Name, out var requirements))
            return null;
        return new ConformanceDrop(
            SkipReason.ConformanceProtocolNotInTypeDatabase,
            $"no C# interface projects the Foundation protocol {protocol.ModuleQualifiedName}, so the C# type "
            + "does not declare it in its base list; the requirements the Swift type itself declares for it "
            + $"({string.Join(", ", requirements)}) are bound as ordinary members, and Swift still sees the conformance",
            $"No action needed: the members the type declares for {protocol.Name} are on the C# type. "
            + "What is absent is only an interface to pass the value as, and none exists for this Foundation "
            + "protocol. A requirement the Swift type leaves to its default implementation is not declared on "
            + "the type, so it is not bound; read it from a Swift wrapper if you need it.");
    }

    /// <summary>
    /// Shared baseline gate for both the conformance-descriptor dictionary path and the
    /// C# interface inheritance path. Filters out unknown protocols, PATs, non-protocols,
    /// and well-known runtime protocols that have direct runtime mappings (Swift.Error → AnyError).
    /// Does NOT apply the cross-module-with-members skip — that is interface-specific and lives
    /// in <see cref="ShouldEmitConformanceInterface"/>.
    /// </summary>
    internal static bool ShouldEmitConformanceDictionary(TypeConformance conformance, ITypeDatabase typeDatabase)
        => ShouldEmitConformanceDictionary(conformance, typeDatabase, out _);

    /// <inheritdoc cref="ShouldEmitConformanceDictionary(TypeConformance, ITypeDatabase)"/>
    /// <param name="drop">
    /// Set when the rejection is a consumer-visible loss worth a report row, null when the rejection
    /// is by design (a well-known runtime protocol, or a marker protocol every type carries) or when
    /// the method returns true. The PAT rejection reports a drop that the caller must treat as
    /// PROVISIONAL: the closed-generic PAT projection runs after the interface loop and can still
    /// surface the conformance, and the drop record cannot be withdrawn once written.
    /// </param>
    internal static bool ShouldEmitConformanceDictionary(
        TypeConformance conformance, ITypeDatabase typeDatabase, out ConformanceDrop? drop)
    {
        drop = null;

        // Preserve existing behavior for Equatable/Hashable even when protocol records are unavailable.
        if (conformance.Protocol.ModuleQualifiedName == "Swift.Equatable")
            return true;
        if (conformance.Protocol.ModuleQualifiedName == "Swift.Hashable" || (conformance.Protocol.Name == "Hashable" && string.IsNullOrEmpty(conformance.Protocol.Module)))
            return true;

        // Well-known runtime protocols (e.g. Swift.Error → AnyError) map to direct runtime types, and
        // the marker protocols (Sendable, Copyable, …) are compiler artifacts every type carries.
        // Neither is a loss, so neither reports — and the check is by NAME, ahead of the record
        // lookup, so a database that happens not to carry them doesn't turn every type's implicit
        // markers into "protocol not in the type database" rows.
        if (TypeDatabaseExtensions.IsWellKnownRuntimeProtocol(conformance.Protocol.ModuleQualifiedName))
            return false;

        // Cross-module protocols need the declaring module's database (--module-database) to have a
        // TypeRecord at all. Without one the conformance is unprojectable — but it is a real loss
        // with a configuration fix, so it reports rather than vanishing.
        if (!typeDatabase.TryGetTypeRecord(conformance.Protocol, out var record))
        {
            drop = FoundationErrorProtocolDrop(conformance.Protocol) ?? new ConformanceDrop(
                SkipReason.ConformanceProtocolNotInTypeDatabase,
                $"the protocol {conformance.Protocol.ModuleQualifiedName} has no entry in the type "
                + "databases this run loaded, so no C# interface could be named for it");
            return false;
        }

        if (record.Kind != TypeRecordKind.Protocol)
        {
            drop = new ConformanceDrop(
                SkipReason.ConformanceProtocolNotInTypeDatabase,
                $"the type database resolves {conformance.Protocol.ModuleQualifiedName} to a "
                + $"{record.Kind}, not a protocol, so the conformance cannot be projected as an "
                + "interface — the entry is likely from a different declaration of the same name");
            return false;
        }

        if (record.Flags.HasFlag(TypeRecordFlags.HasAssociatedTypes))
        {
            drop = new ConformanceDrop(
                SkipReason.ConformanceProtocolHasAssociatedTypes,
                "the protocol has associated types, so its C# interface is generic and cannot be "
                + "named in a base list without type arguments; this conformance does not bind them "
                + "all to concrete types");
            return false;
        }

        // A well-known runtime protocol that DID resolve is caught by the name check above; nothing
        // else needs the record form here.
        return true;
    }

    /// <summary>
    /// Drops, with a report row, a conformance of the generic <paramref name="typeDecl"/> to a protocol
    /// that is or refines a stdlib coding protocol, when the coding conformance cannot be proven
    /// unconditional. The protocol's interface would carry the coding marker either way.
    /// </summary>
    private static bool DropsUnprovenCodingConformance(TypeDecl typeDecl, TypeConformance conformance, ITypeDatabase typeDatabase)
    {
        if (typeDecl.GenericParameters.Count == 0)
            return false;
        foreach (var coding in new[] { "Swift.Encodable", "Swift.Decodable" })
        {
            if (!EquatableConformanceHelper.ProtocolRefines(conformance.Protocol, coding, typeDatabase))
                continue;
            // The refining protocol's own conformance can carry a condition the coding one does not
            // (`Box<T>: Encodable`, `extension Box: Tagged where T == Int`): its interface would
            // still put every instantiation where `any Tagged` is expected.
            var refiner = conformance.Protocol.ModuleQualifiedName;
            if (refiner != coding
                && EquatableConformanceHelper.TryGetInterfaceCondition(typeDecl, typeDatabase, refiner, out var refinerCondition))
            {
                ReportCollector.RecordConformanceDropped(
                    typeDecl, refiner,
                    $"the Swift conformance to {refiner} is declared only `{refinerCondition}`; declaring the "
                    + "interface on the open generic type would let an instantiation outside that condition "
                    + $"be boxed as the {refiner} existential");
                return true;
            }
            if (refiner != coding
                && EquatableConformanceHelper.MayBeDeclaredOnlyUnderAnUnreadClause(typeDecl, typeDatabase, refiner, out var unreadClause))
            {
                ReportCollector.RecordConformanceDropped(
                    typeDecl, refiner,
                    $"the swiftinterface declares no unconditional conformance to {refiner}, and `{unreadClause}` "
                    + "names a type the generator cannot resolve (a type alias, most often), so the conformance "
                    + "may hold only under that condition; declaring the interface on the open generic type could "
                    + $"let an instantiation outside it be boxed as the {refiner} existential");
                return true;
            }
            if (EquatableConformanceHelper.IsConformanceUnconditionalForCSharp(typeDecl, typeDatabase, coding))
                continue;
            ReportCollector.RecordConformanceDropped(
                typeDecl, conformance.Protocol.ModuleQualifiedName,
                EquatableConformanceHelper.TryGetInterfaceCondition(typeDecl, typeDatabase, coding, out var codingCondition)
                    ? $"the Swift conformance to {coding} is declared only `{codingCondition}`; declaring the "
                      + "interface on the open generic type would let an instantiation outside that condition "
                      + $"be boxed as the {coding} existential"
                    : $"the Swift conformance may be conditional on a generic parameter conforming to {coding}, "
                      + "which the ABI JSON does not carry; declaring the interface unconditionally would let an "
                      + $"instantiation whose argument does not conform be boxed as the {coding} existential");
            return true;
        }
        return false;
    }

    /// <summary>
    /// Stricter gate used to decide whether to add a protocol to a concrete type's C# interface
    /// inheritance list. Layers a cross-module-with-members skip on top of the dictionary gate:
    /// cross-module protocols with emittable members cannot be safely declared as inheritance
    /// because the generator cannot produce stubs for cross-module protocol requirements
    /// (CS0535 at compile time). The dictionary / IExistentialBoxable path is broader — it
    /// only needs the conformance descriptor symbol, not C# member stubs — so a conformance
    /// can land in <c>_protocolConformanceSymbols</c> without surfacing as a direct interface.
    /// Same-module protocols are validated by <c>CanFullyImplementProtocol</c> in the caller.
    /// </summary>
    /// <param name="drop">
    /// Set when the conformance is dropped for a reason worth reporting to a consumer, null otherwise
    /// (including when the method returns true). Filled both here — by the cross-module-with-members
    /// gate — and by the shared dictionary gate, which reports an unresolvable protocol and a PAT.
    /// The marker protocols every type carries (Sendable, Copyable, …) stay silent: "the interface
    /// was not emitted" is the design there rather than a loss. A PAT drop is PROVISIONAL; see
    /// <see cref="ShouldEmitConformanceDictionary(TypeConformance, ITypeDatabase, out ConformanceDrop?)"/>.
    /// </param>
    internal static bool ShouldEmitConformanceInterface(
        TypeConformance conformance, string moduleName, ITypeDatabase typeDatabase, out ConformanceDrop? drop)
    {
        if (!ShouldEmitConformanceDictionary(conformance, typeDatabase, out drop))
            return false;

        // Equatable/Hashable always project, even when the record is unavailable — their
        // dictionary-only behaviour is handled by the caller.
        if (conformance.Protocol.ModuleQualifiedName == "Swift.Equatable")
            return true;
        if (conformance.Protocol.ModuleQualifiedName == "Swift.Hashable" || (conformance.Protocol.Name == "Hashable" && string.IsNullOrEmpty(conformance.Protocol.Module)))
            return true;
        // The coding protocols' interfaces are runtime markers with no members, so the
        // cross-module member-stub gate below has nothing to protect.
        if (TypeDatabaseExtensions.IsStdlibCodingProtocol(conformance.Protocol.ModuleQualifiedName))
            return true;

        // ShouldEmitConformanceDictionary already filtered missing records; this lookup
        // is for the cross-module gate that consumes EmittedMemberCount.
        if (!typeDatabase.TryGetTypeRecord(conformance.Protocol, out var record))
            return false;

        // The protocol's mangled name encodes its umbrella module (e.g. RealityKit for
        // RealityFoundation.HasAnchoring); the type record's CSharpTypeName.Namespace
        // is the real declaring module. Compare against the resolved module so a
        // same-module-via-umbrella conformance is not falsely treated as cross-module.
        var resolvedProtocolModule = ResolveProtocolEmissionModule(conformance, typeDatabase);
        if (resolvedProtocolModule != moduleName && conformance.Protocol.Module != moduleName)
        {
            // EmittedMemberCount == null means an older database without this field.
            // Conservatively skip to avoid potential CS0535.
            if (record.EmittedMemberCount == null || record.EmittedMemberCount > 0)
            {
                drop = new ConformanceDrop(
                    SkipReason.ConformanceNotFullyImplementable,
                    record.EmittedMemberCount == null
                        ? $"the protocol is declared in another module ({resolvedProtocolModule}) and this type " +
                          "database does not record how many members it emits, so the conformance is dropped conservatively"
                        : $"the protocol is declared in another module ({resolvedProtocolModule}) and has " +
                          $"{record.EmittedMemberCount} emitted requirement(s) — the generator cannot produce the " +
                          "cross-module member stubs the C# interface would demand");
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Renders a conformance drop's cause for the report, naming the first unmet requirement when the
    /// validator identified one. The fallback covers validator paths that reject without pinning a
    /// single requirement (a cycle guard, or an inherited protocol that failed without a gap).
    /// </summary>
    private static string DescribeConformanceGap(ConformanceGap? gap) =>
        gap is { } unmet
            ? $"first unmet requirement: {unmet}"
            : "the conforming type cannot fully implement this protocol's requirements in C#";
}

    /// <summary>
    /// Helper for emitting ToString() override on types conforming to CustomStringConvertible.
    /// </summary>
    internal static class ToStringHelper
    {
        /// <summary>
        /// Checks if the type has a non-static 'description' property returning Swift.String
        /// (indicating CustomStringConvertible conformance) and returns the emitted C# property name.
        /// </summary>
        public static bool TryGetDescriptionPropertyName(
            TypeDecl typeDecl,
            Dictionary<string, string>? renames,
            out string propertyName,
            Dictionary<string, string>? enumPropertyRenames = null)
        {
            propertyName = "";

            var descProp = typeDecl.Properties.FirstOrDefault(p =>
                p.Name == "description" &&
                !p.IsStatic &&
                p.WasEmitted &&
                // An actor-isolated `description` binds only as Get{Name}Async, so there is no
                // synchronous property for ToString to return.
                p.Accessors.Any(a => a is GetAccessorDecl { Method.IsAsync: false }) &&
                p.SwiftTypeSpec is NamedTypeSpec named &&
                named.Name == "Swift.String");

            if (descProp == null)
                return false;

            propertyName = NameProvider.GetFinalMemberName(
                NameProvider.GetPropertyName(descProp, typeDecl), renames);
            // A `description` property renamed away from a colliding enum case (DescriptionValue)
            // must be referenced under that name here too. No-op unless the enum channel maps it.
            propertyName = NameProvider.GetFinalMemberName(propertyName, enumPropertyRenames);
            return true;
        }

        /// <summary>
        /// Emits 'public override string ToString() => PropertyName;' if the type has a description property.
        /// </summary>
        public static void EmitToStringIfDescriptionExists(
            IndentedTextWriter writer,
            TypeDecl typeDecl,
            Dictionary<string, string>? renames,
            Dictionary<string, string>? enumPropertyRenames = null)
        {
            if (TryGetDescriptionPropertyName(typeDecl, renames, out var propertyName, enumPropertyRenames))
            {
                writer.WriteLine($"public override string ToString() => {propertyName};");
                writer.WriteLine();
            }
        }
    }
}
