// Copyright (c) Microsoft Corporation.
// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System.CodeDom.Compiler;

namespace BindingsGeneration
{
    internal partial class WrapperEmitter
    {
        /// <summary>
        /// Opens a wrapper body with a <c>ref</c> alias for every parameter whose marshalling base
        /// name had to move out of the way of a sibling parameter.
        ///
        /// <para>The scratch locals a parameter's marshalling mints are spelled from that parameter's
        /// own name plus a suffix (<c>{p}Buffer</c>, <c>{p}Swift</c>, <c>{p}Handle</c>, the ObjC
        /// container owners, …). A DIFFERENT parameter is free to be named exactly what one of those
        /// locals is spelled, and the emitted body then declares a local over a parameter already in
        /// scope. Deduplicating parameters against each other never sees it, because neither
        /// parameter name repeats.</para>
        ///
        /// <para>The escape moves the derived names, never the public ones: the parameter that mints
        /// them marshals under an internal base identifier, bound here to the real parameter. A
        /// <c>ref</c> alias — not a copy — so a read through it and a writeback to it are the same
        /// storage the caller passed, which is what an <c>inout</c> parameter needs. Emitted only for
        /// the parameters that actually moved, so a signature with no such shadowing is unchanged.</para>
        /// </summary>
        private void EmitMarshallingBaseAliases(CSharpWriter csWriter)
            => PInvokeEmitter.EmitMarshallingBaseAliases(csWriter, _env);

        /// <summary>
        /// Emits a Swift wrapper for methods returning opaque types (some Protocol).
        /// The wrapper calls the original function and boxes the return value into an
        /// existential container (any Protocol) that matches the C# ExistentialContainer type.
        /// </summary>
        private void EmitOpaqueReturnWrapper(SwiftWriter swiftWriter)
        {
            if (!_requiresOpaqueReturnWrapper)
                return;

            // Async / throwing methods are handled by their own harness — EmitAsync emits a
            // Task-based callback wrapper (which already boxes the opaque return into an
            // existential) and the C# P/Invoke that targets it. This thin @_silgen_name alias
            // emits a synchronous `return self.method()` with no `try`/`await`, so for an async
            // or throwing method it (a) fails to compile ("'async' call …", "call can throw …")
            // and (b) for async collides on the shared `{mangled}_async` symbol + PInvoke name
            // the async harness already owns — a duplicate definition. Skip it: the alias is
            // only valid for synchronous, non-throwing opaque-return methods.
            if (_env.MethodDecl.IsAsync || _env.MethodDecl.Throws)
                return;

            // When the method has a @_cdecl wrapper, the standard wrapper body already handles
            // opaque returns via initializeMemory(as: (any Protocol).self). The @_silgen_name
            // wrapper is only needed as a fallback when no @_cdecl wrapper is available.
            if (_env.MethodDecl.UsesCdeclMethodWrapper || _env.MethodDecl.UsesCdeclPropertyWrapper)
                return;

            var returnTypeSpec = _env.MethodDecl.CSSignature.First().SwiftTypeSpec as ProtocolListTypeSpec;
            if (returnTypeSpec == null)
                return;

            // Build the "any Protocol1 & Protocol2" return type string
            var anyReturnType = "any " + string.Join(" & ", returnTypeSpec.Protocols.Keys.Select(p => p.Name));

            var parentTypeName = (_env.ParentDecl as TypeDecl)?.SwiftTypeName;
            bool isInstanceMethod = _env.MethodDecl.MethodType != MethodType.Static;
            bool isAccessor = _env.MethodDecl.IsAccessor;

            // Build Swift parameter list (matching the original function's signature)
            var opaqueDerefLines = new List<string>();
            var methodParams = _env.MethodDecl.CSSignature
                .Skip(1)
                .Select(p =>
                {
                    if (OptionalPointerWrapperEmitter.ShouldWidenParam(p, _env.BoundGenericsHandler))
                    {
                        opaqueDerefLines.Add(OptionalPointerWrapperEmitter.GetDerefCode(p, p.Name, p.Name, _env.TypeDatabase));
                        return $"{p.Name}: Swift.UnsafeRawPointer";
                    }
                    return $"{p.Name}: {(p.IsGeneric ? _env.MethodDecl.GenericParameters.Find(g => g.TypeName == p.SwiftTypeSpec.ToString())!.SugaredTypeName : p.SwiftTypeSpec)}";
                });

            string parameters = string.Join(", ", methodParams);

            // Build the argument forwarding list
            var methodCallArgs = string.Join(", ", _env.MethodDecl.CSSignature.Skip(1)
                .Select(p =>
                {
                    var valueRef = OptionalPointerWrapperEmitter.ShouldWidenParam(p, _env.BoundGenericsHandler)
                        ? $"{p.Name}Val" : p.Name;
                    // Provenance-aware call label (canonical builder) — preserves labels that
                    // genuinely begin with '_' (e.g. _self) and backtick-escapes keywords.
                    return $"{CdeclParamMapper.BuildSwiftCallArgLabel(p)}{valueRef}";
                }));

            var genericParams = _env.MethodDecl.IsGeneric
                ? $"<{string.Join(", ", _env.MethodDecl.GenericParameters.Select(p => p.SugaredTypeName))}>"
                : "";

            var whereClause = _env.MethodDecl.IsGeneric
                ? WrapperEmitterHelpers.BuildSwiftWhereClause(_env.MethodDecl.GenericParameters)
                : "";

            // Pre-format deref lines for insertion into raw string templates
            var extDerefCode = opaqueDerefLines.Count > 0
                ? string.Join("\n                    ", opaqueDerefLines) + "\n                    "
                : "";
            var freeDerefCode = opaqueDerefLines.Count > 0
                ? string.Join("\n                ", opaqueDerefLines) + "\n                "
                : "";

            // Determine if wrapper needs @MainActor annotation (only for @MainActor, not custom actors)
            bool needsMainActor = WrapperValidation.NeedsMainActorAnnotation(
                _env.ParentDecl, _env.MethodDecl.IsMainActorIsolated, _env.MethodDecl.IsNonisolated);
            var mainActorAttr = needsMainActor ? "@MainActor " : "";

            // Merge the method's availability with its parent type chain so the
            // opaque-return @_silgen_name wrapper can reference newer SDK APIs.
            // The availability must sit on the `extension ... {` line itself (the
            // extended type may be gated), not just on the inner function.
            var mergedAvailability = WrapperEmitterHelpers.MergeAvailability(
                _env.MethodDecl.AvailabilityAnnotations, _env.ParentDecl);
            var extensionAvailabilityLines = BuildAvailabilityAttributeLines(mergedAvailability, separator: "\n            ");
            var extensionAvailabilityPrefix = extensionAvailabilityLines.Length > 0
                ? extensionAvailabilityLines + "\n            "
                : string.Empty;
            var extensionWhereClause = WrapperEmitterHelpers.BuildParentSameTypeExtensionWhere(
                _env.MethodDecl, _env.ParentDecl as TypeDecl);

            // The @_silgen_name wrapper below is symbol-bearing, but its enclosing plain extension
            // is not — a compile failure on the `extension ... {` header (a gated extended type, an
            // unsatisfiable where-clause) tiles to the coarse module scope. The anchor, led ahead of
            // the extension's availability prefix, pins that symbol-less extension block to the member
            // that owns it; the post-processor strips it with the extension it names. The free-function
            // branch emits no extension, so it needs none.
            var originAnchor = OriginAnchorEmitter.LineForWrapper(_env.MethodDecl);

            if (parentTypeName != null)
            {
                if (isAccessor)
                {
                    // Property getter wrapper - strip the _Get/_Set suffix to get the Swift property name
                    var propertyName = _env.MethodDecl.Name;
                    if (propertyName.EndsWith("_Get")) propertyName = propertyName.Substring(0, propertyName.Length - 4);
                    else if (propertyName.EndsWith("_Set")) propertyName = propertyName.Substring(0, propertyName.Length - 4);
                    var staticModifier = !isInstanceMethod ? "static " : "";
                    swiftWriter.WriteLine($$"""
            {{originAnchor}}
            {{extensionAvailabilityPrefix}}extension {{parentTypeName.ModuleQualifiedName}}{{extensionWhereClause}} {
                {{mainActorAttr}}@_silgen_name("{{NameProvider.GetMangledName(_env.EmissionSymbol, _env.MethodDecl)}}")
                public {{staticModifier}}var _sb_{{propertyName}}: {{anyReturnType}} {
                    return {{(!isInstanceMethod ? parentTypeName.ModuleQualifiedName + "." : "self.")}}{{propertyName}}
                }
            }
            """);
                    // The attribute names the getter, so the alias is the getter function.
                    DescribeOpaqueReturnAlias(
                        $"@_silgen_name(\"{NameProvider.GetMangledName(_env.EmissionSymbol, _env.MethodDecl)}\")\n"
                        + $"public {staticModifier}func _sb_{propertyName}() -> {anyReturnType} {{",
                        mergedAvailability, (TypeDecl)_env.ParentDecl!);
                }
                else
                {
                    // Method wrapper
                    var staticModifier = !isInstanceMethod ? "static " : "";
                    var callPrefix = !isInstanceMethod ? $"{parentTypeName.ModuleQualifiedName}." : "self.";
                    swiftWriter.WriteLine($$"""
            {{originAnchor}}
            {{extensionAvailabilityPrefix}}extension {{parentTypeName.ModuleQualifiedName}}{{extensionWhereClause}} {
                {{mainActorAttr}}@_silgen_name("{{NameProvider.GetMangledName(_env.EmissionSymbol, _env.MethodDecl)}}")
                public {{staticModifier}}func {{NameProvider.GetPInvokeName(_env.EmissionSymbol, _env.MethodDecl)}}{{genericParams}}({{parameters}}) -> {{anyReturnType}}{{whereClause}} {
                    {{extDerefCode}}return {{callPrefix}}{{_env.MethodDecl.Name}}({{methodCallArgs}})
                }
            }
            """);
                    DescribeOpaqueReturnAlias(
                        $"@_silgen_name(\"{NameProvider.GetMangledName(_env.EmissionSymbol, _env.MethodDecl)}\")\n"
                        + $"public {staticModifier}func {NameProvider.GetPInvokeName(_env.EmissionSymbol, _env.MethodDecl)}{genericParams}({parameters}) -> {anyReturnType}{whereClause} {{",
                        mergedAvailability, (TypeDecl)_env.ParentDecl!);
                }
            }
            else
            {
                // Free function wrapper (module-level)
                var moduleName = _env.MethodDecl.ModuleDecl?.Name ?? "";
                var freeAvailabilityLines = BuildAvailabilityAttributeLines(mergedAvailability, separator: "\n            ");
                var freeAvailabilityPrefix = freeAvailabilityLines.Length > 0
                    ? freeAvailabilityLines + "\n            "
                    : string.Empty;
                swiftWriter.WriteLine($$"""
            {{freeAvailabilityPrefix}}{{mainActorAttr}}@_silgen_name("{{NameProvider.GetMangledName(_env.EmissionSymbol, _env.MethodDecl)}}")
            public func {{NameProvider.GetPInvokeName(_env.EmissionSymbol, _env.MethodDecl)}}{{genericParams}}({{parameters}}) -> {{anyReturnType}}{{whereClause}} {
                {{freeDerefCode}}return {{(moduleName.Length > 0 ? moduleName + "." : "")}}{{_env.MethodDecl.Name}}({{methodCallArgs}})
            }
            """);
                DescribeOpaqueReturnAlias(
                    $"@_silgen_name(\"{NameProvider.GetMangledName(_env.EmissionSymbol, _env.MethodDecl)}\")\n"
                    + $"public func {NameProvider.GetPInvokeName(_env.EmissionSymbol, _env.MethodDecl)}{genericParams}({parameters}) -> {anyReturnType}{whereClause} {{",
                    mergedAvailability, declaringType: null);
            }
        }

        /// <summary>
        /// Describes the opaque-return alias from its declaration, so the binding's Swift-convention
        /// transition carries its facts. A member alias is written in an extension of the parent.
        /// </summary>
        private void DescribeOpaqueReturnAlias(
            string declaration, IReadOnlyList<AvailabilityAnnotation>? availability, TypeDecl? declaringType) =>
            _emissionContext.RegisterSyntheticSwiftDeclaration(
                [declaration],
                SwiftWrapperSynthesizer.OpaqueReturnAlias,
                PInvokeEmitHelper.ResolveWrapperLibrary(_env.TypeDatabase),
                forwards: _env.EmissionSymbol,
                declaringType: declaringType is null ? null : SyntheticSwiftDeclaringType.Of(declaringType),
                availability: SyntheticSwiftFunction.FloorsOf(availability));

        /// <summary>
        /// Builds a joined string of <c>@available(Platform Version, *)</c> attributes using the
        /// supplied separator. Returns empty when there are no annotations. Deduped by
        /// platform+version (mirrors <see cref="WrapperEmitterHelpers.EmitSwiftAvailability"/>).
        /// </summary>
        private static string BuildAvailabilityAttributeLines(IReadOnlyList<AvailabilityAnnotation>? annotations, string separator)
        {
            // Route through the shared helper so per-platform deduplication and the
            // macCatalyst-tracks-iOS lift apply uniformly to every wrapper variant.
            var keys = WrapperEmitterHelpers.CollectStrictestAvailabilityKeys(annotations);
            if (keys.Count == 0)
                return string.Empty;

            var parts = new List<string>(keys.Count);
            foreach (var key in keys)
                parts.Add($"@available({key}, *)");
            return string.Join(separator, parts);
        }

        /// <summary>
        /// Returns true when the given NamedTypeSpec is registered in the TypeDatabase as a
        /// Swift struct or enum (i.e., an actual value type) — even if it lives in an
        /// AutoBridge Apple framework module where <see cref="TypeDatabaseExtensions.IsObjCModuleType"/>
        /// would otherwise assume ObjC class semantics.
        ///
        /// Context: newer Apple frameworks (AuthenticationServices, etc.) keep introducing
        /// Swift-native struct types that aren't in AppleFrameworkRegistry.ValueTypes. Without
        /// this check, the caller's parameter marshalling path emits <c>x?.Handle ?? IntPtr.Zero</c>
        /// (ObjC class idiom) for a type that actually exposes <c>.Payload</c> (Swift struct idiom).
        /// </summary>
        private static bool IsKnownSwiftValueType(NamedTypeSpec typeSpec, ITypeDatabase typeDatabase)
        {
            var swiftTypeName = SwiftTypeName.FromModuleQualifiedName(typeSpec.Name);
            if (!typeDatabase.TryGetTypeRecord(swiftTypeName, out var record))
                return false;
            return record.Kind == TypeRecordKind.Struct || record.Kind == TypeRecordKind.Enum;
        }

        /// <summary>
        /// True when this argument must be handed to the callee at +1, so the arm marshalling it
        /// emits the transfer and disarms its own destroy.
        ///
        /// <para>Ownership is a property of the callee, not of the C# type, which is why every arm
        /// that hands a value across asks this one question — and asks it of an ownership oracle
        /// rather than of the Optional-width oracle beside it. A Swift-source wrapper borrows its
        /// parameter, so transferring there would drop the only release and leak; the native
        /// assembly thunk introduces no frame at all, so the callee's <c>@owned</c> convention
        /// reaches this caller unchanged and the value must be handed over exactly as on a direct
        /// call.</para>
        /// </summary>
        private bool ConsumedByDirectCallee(ArgumentDecl argumentDecl)
            => CalleeArgumentOwnership.IsHandedOverToCallee(_env.MethodDecl, argumentDecl);

        /// <summary>
        /// The handle an ObjC-bridged or ObjC-rooted argument crosses as. The handle is read off an
        /// object the managed side keeps owning, so when the callee consumes the argument it is
        /// retained first — isa-dispatched (an NSObject-rooted payload needs <c>objc_retain</c>, not
        /// <c>swift_retain</c>) and null-tolerant — or the callee's release would take a count
        /// nobody transferred. Shared with the operator body, which extracts these handles itself.
        ///
        /// <para>The retain is a lease (<c>OwnedArgument.ObjectTransfer</c>) declared in the call's
        /// scope rather than a bare retain: a later argument's preparation, or native entry, can
        /// throw before the callee runs, and the lease then releases the count it took. The call
        /// completes it straight after native return, with the other hand-overs.</para>
        /// </summary>
        /// <param name="localName">The <c>IntPtr</c> local the P/Invoke argument names.</param>
        /// <param name="handleExpression">Reads the handle off its owner.</param>
        /// <param name="owner">The managed owner kept alive until the lease ends, or null.</param>
        private void EmitObjCArgumentHandleLocal(CSharpWriter csWriter, string localName,
            string handleExpression, string leaseBaseName, string? owner, bool handedOverToCallee)
        {
            if (!handedOverToCallee)
            {
                csWriter.WriteLine($"IntPtr {localName} = {handleExpression};");
                // The callee borrows the pointer: its owner is held until the call returns.
                if (owner is not null)
                    _borrowedObjectArgumentNames.Add(owner);
                return;
            }
            var leaseName = RegisterOwnedArgumentTransfer(leaseBaseName);
            csWriter.WriteLine($"using var {leaseName} = new global::Swift.Runtime.OwnedArgument.ObjectTransfer({handleExpression}, {owner ?? "null"});");
            csWriter.WriteLine($"IntPtr {localName} = {leaseName}.Pointer;");
        }

        /// <summary>
        /// The operator body's form of <see cref="EmitObjCArgumentHandleLocal"/>: the operator writes
        /// its own handle locals, and this call-site emitter completes the lease after the call.
        /// </summary>
        internal void EmitCallSiteObjCArgumentHandle(CSharpWriter csWriter, string localName,
            string handleExpression, string operandName, bool handedOverToCallee)
            => EmitObjCArgumentHandleLocal(csWriter, localName, handleExpression, operandName, operandName, handedOverToCallee);

        /// <summary>
        /// Hands a handle local a projection's setup declared (<c>MarshalPlan.OwnedHandOverHandle</c>)
        /// to a consuming callee through the same rollback-capable lease.
        /// </summary>
        private void EmitObjectArgumentTransfer(CSharpWriter csWriter, string parameterName, string handleLocal)
        {
            var leaseName = RegisterOwnedArgumentTransfer(parameterName);
            csWriter.WriteLine($"using var {leaseName} = new global::Swift.Runtime.OwnedArgument.ObjectTransfer({handleLocal}, {parameterName});");
        }

        /// <summary>
        /// True when a consumed argument's <c>+1</c> may be minted by the value-witness transfer
        /// lease — i.e. the argument is handed over to the callee AND its value can be copied at all.
        ///
        /// <para>The lease's mechanism is <c>InitializeWithCopy</c> on the value witness. For a
        /// <c>~Copyable</c> type that witness is <c>__swift_cannot_copy_noncopyable_type</c>: not a
        /// diagnostic, not a compile error, an unconditional trap the first time the member is
        /// called. So "the callee consumes this" and "we may mint a count for it" are two different
        /// questions, and every arm that emits the lease has to ask the second one. Ownership for a
        /// <c>~Copyable</c> argument is already modelled end to end by the <c>SafeHandlePin</c> /
        /// <c>MarkConsumed</c> preflight paired with the wrapper's <c>.move()</c>, so there is
        /// nothing left for a transfer lease to do — it can only trap.</para>
        ///
        /// <para>This is the predicate half of the same guard <c>GetPassThroughConsumedArguments</c>
        /// applies on the pass-through lane; it lives here so the two projection-driven arms (the
        /// <c>MarshalPlan.OwnedValueArgument</c> arm and the frozen-struct-as-class arm) cannot
        /// answer it differently.</para>
        /// </summary>
        private bool TransfersConsumedArgumentByValueWitness(ArgumentDecl argumentDecl)
            => ConsumedByDirectCallee(argumentDecl) &&
               !WrapperValidation.IsNonCopyableType(
                   argumentDecl.SwiftTypeSpec, _env.TypeDatabase, _env.MethodDecl.ModuleDecl);

        /// <summary>
        /// Emits the +1 for a consumed argument whose lowered buffer is read out of a wrapper the
        /// CALLER keeps owning — a frozen-struct parameter, a transient <c>SwiftString</c>, a
        /// collection or Optional carrier. Passing those bits borrowed to a callee that releases
        /// them costs the referenced objects a count they never received.
        ///
        /// <para>The count is minted on the value in place through its value witness rather than
        /// donated off the wrapper. Donating (a <c>MarkConsumed</c>) only works where the wrapper is
        /// an emitter-built temporary; a parameter the consumer handed in is a live object whose own
        /// destroy must stay armed, and one uniform mechanism spares every arm from having to
        /// classify which of the two it holds.</para>
        ///
        /// <para>The lease rolls the copy back if later setup or native entry fails. Native
        /// return completes it before managed error/result conversion.</para>
        /// </summary>
        private void EmitOwnedArgumentRetain(
            CSharpWriter csWriter, ArgumentDecl argumentDecl, string carrierTypeName, string payloadExpression)
        {
            if (!TransfersConsumedArgumentByValueWitness(argumentDecl))
                return;

            EmitOwnedValueArgumentTransfer(csWriter, NameProvider.GetMarshallingBaseName(argumentDecl),
                carrierTypeName, payloadExpression);
        }

        /// <summary>
        /// Hands the consumed arguments that need no marshalling to the callee at +1.
        ///
        /// <para>A plain class argument needs no marshalling: the P/Invoke slot is the object's own
        /// payload handle, so the call site renders it as <c>{name}.Payload</c> and no arm above ever
        /// runs for it. That is exactly why its ownership went unmodelled — the shapes that DO get
        /// marshalled each spell the transfer in their own idiom (a transferring carrier accessor, a
        /// value-witness copy, a <c>MarkConsumed</c> on the payload), and a value passed straight
        /// through had nowhere to say it. Against a callee that consumes its argument, passing the
        /// object untouched is an under-retain: the strong store takes zero net counts and the object
        /// is over-released when the slot is next written or the owner is deinitialized.</para>
        ///
        /// <para>Every consumed argument is walked, not just the first: a subscript setter takes its
        /// indices <c>@owned</c> alongside the new value, and an initializer consumes each of its
        /// value parameters, so a class in any of those slots needs the same retain.</para>
        ///
        /// <para>The same <c>SafeHandle</c> slot also carries a NON-FROZEN struct, which is
        /// address-only across the ABI and travels as the pointer read off the caller's own wrapper.
        /// A consuming callee takes over the contents at that address, so borrowing them costs the
        /// struct's reference-typed fields a count nobody transferred — and the caller's wrapper
        /// destroys the same value again when it is disposed. Its transfer is the value-witness copy
        /// rather than a refcount bump, because the <c>+1</c> to hand over lives in whatever the
        /// payload buffer references (a class field, a large <c>String</c>'s storage) and only the
        /// value witness knows where. Donating off the wrapper is not available here either: the
        /// parameter is a live object the consumer handed in, whose own destroy must stay armed.
        /// Every other consumed argument is either trivially copyable, with no count to transfer, or
        /// already routed through an arm that models its ownership.</para>
        /// </summary>
        private void EmitConsumedArgumentHandOvers(CSharpWriter csWriter)
        {
            foreach (var (csName, record) in GetPassThroughConsumedArguments())
            {
                if (record.Kind == TypeRecordKind.Class)
                {
                    // Provisional +1 and pin share one lease. A later argument/setup/entry failure
                    // rolls this retain back; native return completes it before error conversion.
                    var leaseName = RegisterOwnedArgumentTransfer(csName);
                    csWriter.WriteLine($"using var {leaseName} = new global::Swift.Runtime.OwnedArgument.ClassTransfer({csName}.Payload);");
                }
                else if (record.Kind == TypeRecordKind.Struct)
                {
                    // The call passes the copy this lease holds (NonFrozenSafeHandleType.HandsOverCopy),
                    // so the lease takes the name the call-argument renderer derives for it.
                    var parameter = _pInvokeSignature.Parameters.First(p => p.Name == csName);
                    if (parameter.Type is not MarshalledType.NonFrozenSafeHandleType { HandsOverCopy: true })
                        throw new InvalidOperationException(
                            $"Consumed non-frozen struct argument '{csName}' of {_env.MethodDecl.Name} is not marked as a " +
                            "copy hand-over on its P/Invoke parameter; the call would pass the caller's own payload.");
                    var leaseName = Signature.ValueHandOverLeaseName(parameter, _env.SyntheticLocals);
                    if (_ownedArgumentTransfers.Contains(leaseName))
                        throw new InvalidOperationException(
                            $"Value hand-over lease '{leaseName}' of {_env.MethodDecl.Name} collides with another transfer.");
                    _ownedArgumentTransfers.Add(leaseName);
                    csWriter.WriteLine($"using var {leaseName} = {BeginValueHandOver(record.CSharpTypeName.ToString(), $"{csName}.Payload")};");
                }
            }
            EmitExistentialArgumentLeases(csWriter);
        }

        /// <summary>
        /// Declares the lease each existential argument of a direct Swift-convention call is held by
        /// (<see cref="Signature.GetExistentialArgumentLease"/>), in the scope the call is written
        /// in. The call statement reads the leases by name. A lease the callee consumes is completed
        /// with the other hand-overs straight after the call.
        /// </summary>
        private void EmitExistentialArgumentLeases(CSharpWriter csWriter)
        {
            foreach (var parameter in _pInvokeSignature.Parameters)
            {
                if (Signature.GetExistentialArgumentLease(parameter, _env.SyntheticLocals) is not { } lease)
                    continue;
                csWriter.WriteLine(lease.Declaration);
                if (lease.CompletesOnNativeReturn)
                    _ownedArgumentTransfers.Add(lease.Name);
            }
        }

        private readonly List<string> _ownedArgumentTransfers = new();
        private SyntheticNameScope? _ownedArgumentTransferNames;

        private string RegisterOwnedArgumentTransfer(string parameterName)
        {
            _ownedArgumentTransferNames ??= new SyntheticNameScope(_wrapperSignature.Parameters.Select(p => p.Name)
                .Concat(new[] { ReturnLocalName, ResultPtrName, HasValuePtrName, SwiftIndirectResultName,
                    BufferPtrName, ReturnMetadataName, _env.SyntheticLocals.InnerMetadata }));
            var name = _ownedArgumentTransferNames.Reserve($"{NameProvider.StripVerbatimPrefix(parameterName)}OwnedTransfer");
            _ownedArgumentTransfers.Add(name);
            return name;
        }

        /// <summary>
        /// Declares the lease that holds the value-witness copy a consuming callee is handed. The
        /// copy is what crosses: a value passed in registers is read out of the caller's own
        /// payload, whose bits the copy's equal, and a value passed by address is handed the
        /// copy's <c>Pointer</c> (<see cref="_valueHandOverLeases"/>), never the caller's storage.
        /// </summary>
        private void EmitOwnedValueArgumentTransfer(CSharpWriter csWriter, string parameterName,
            string carrierTypeName, string payloadExpression)
        {
            var leaseName = RegisterOwnedArgumentTransfer(parameterName);
            _valueHandOverLeases[parameterName] = leaseName;
            csWriter.WriteLine($"using var {leaseName} = {BeginValueHandOver(carrierTypeName, payloadExpression)};");
        }

        private static string BeginValueHandOver(string carrierTypeName, string payloadExpression)
            => $"global::Swift.Runtime.OwnedArgument.BeginValueHandOver<{carrierTypeName}>({payloadExpression})";

        /// <summary>The value hand-over lease declared for each consumed argument, by marshalling name.</summary>
        private readonly Dictionary<string, string> _valueHandOverLeases = new();

        private void EmitConsumedArgumentTransfersCompleted(CSharpWriter csWriter)
        {
            // Completion reads the actual creation inventory, never independently reselects args.
            foreach (var leaseName in _ownedArgumentTransfers)
                csWriter.WriteLine($"{leaseName}.Complete();");
        }

        // Marshalled/generic carriers register their handover where their setup is emitted.
        private IEnumerable<(string Name, TypeRecord Record)> GetPassThroughConsumedArguments()
        {
            foreach (var argumentDecl in _env.MethodDecl.CSSignature.Skip(1))
            {
                if (!ConsumedByDirectCallee(argumentDecl))
                    continue;
                var csName = NameProvider.GetMarshallingBaseName(argumentDecl);
                if (!_pInvokeSignature.Parameters.Any(p => p.Name == csName
                                                           && p.Type is MarshalledType.NonFrozenSafeHandleType))
                    continue;
                if (argumentDecl.SwiftTypeSpec is not NamedTypeSpec namedSpec || namedSpec.GenericParameters.Count > 0)
                    continue;
                // A ~Copyable argument NEVER hands over this way. Both hand-over arms below copy:
                // ClassTransfer takes a provisional ARC +1, and BeginValueTransfer calls the value
                // witness InitializeWithCopy — which for a non-copyable type is
                // __swift_cannot_copy_noncopyable_type, an unconditional trap rather than a compile
                // error. Ownership for these is already modelled end to end by the SafeHandlePin /
                // MarkConsumed preflight paired with the wrapper's `.move()`, so there is nothing
                // left for a transfer lease to do. This is the guard half of the constructor fix:
                // the wrapper path is now open to ~Copyable constructors, and this makes sure no
                // future routing change can walk one back into BeginValueTransfer.
                if (WrapperValidation.IsNonCopyableType(
                        argumentDecl.SwiftTypeSpec, _env.TypeDatabase, _env.MethodDecl.ModuleDecl))
                    continue;
                var swiftTypeName = SwiftTypeName.FromModuleQualifiedName(namedSpec.Name);
                if (_env.TypeDatabase.TryGetTypeRecord(swiftTypeName, out var record))
                    yield return (csName, record);
            }
        }

        /// <summary>
        /// Emits bound generic argument marshalling.
        /// Skips arguments that have type conversion (those are handled by EmitTypeConversions).
        /// </summary>
        private void EmitBoundGenericArguments(CSharpWriter csWriter)
        {
            foreach (var argumentDecl in _env.MethodDecl.CSSignature.Skip(1).Where(_env.BoundGenericsHandler.IsBoundGeneric))
            {
                // Skip if this argument uses type conversion (already handled in EmitTypeConversions),
                // but only if the projection factory can actually handle it. For cases like
                // Array<BoundGeneric> where the inner type has generic parameters, the factory
                // returns null and EmitTypeConversions won't emit the buffer variable — so we
                // must handle it here via the bound generic buffer extraction path.
                if (!_env.MethodDecl.IsAccessor && MarshallingHelpers.IsConvertibleType(argumentDecl.SwiftTypeSpec))
                {
                    var projection = s_projectionFactory.Project(argumentDecl.SwiftTypeSpec,
                        _env.NewProjectionContext(isParameter: true, genericContext: _genericContext, parentTypeDecl: _env.ParentDecl as TypeDecl));
                    if (projection != null)
                        continue;
                }

                // Skip Optional<existential> — handled by dedicated existential marshalling path
                if (_env.ExistentialHandler.IsOptionalExistential(argumentDecl.SwiftTypeSpec))
                    continue;

                // Skip decomposed Optional setter params — P/Invoke uses (IntPtr, byte) directly,
                // no bound generic buffer extraction needed. PropertyHandler.EmitSetter passes
                // payload + hasValue directly to the accessor method.
                if (_env.MethodDecl.UsesCdeclPropertyWrapper &&
                    !_env.MethodDecl.IsSubscriptAccessor &&
                    OptionalMarshalClassifier.IsDecomposed(argumentDecl.SwiftTypeSpec, _env.TypeDatabase))
                    continue;

                // Optional<ObjC> accessor setter: parameter is already IntPtr (nullable pointer ABI).
                // Just alias to the buffer name that the P/Invoke expects.
                //
                // The property conversion that produced this pointer read it off a managed wrapper
                // that keeps owning the object, so it arrives borrowed. That suits a @_cdecl
                // wrapper, which takes its parameter borrowed as well — but a direct setter is
                // Swift's own accessor, and Swift lowers a setter's new value as @owned. Handing a
                // borrowed pointer to a callee that releases it costs the object a retain it never
                // received, and the managed wrapper releases the same object again later; the crash
                // surfaces on whichever thread touches it after the count reaches zero. Retaining
                // isa-dispatched (not swift_retain: an NSObject-rooted payload needs objc_retain)
                // gives the callee the +1 its convention says it was passed, and leaves the managed
                // wrapper's own release balanced.
                if (_env.MethodDecl.IsAccessor && MarshallingHelpers.IsOptionalObjCBridged(argumentDecl.SwiftTypeSpec, _env.TypeDatabase))
                {
                    var csName = NameProvider.GetMarshallingBaseName(argumentDecl);
                    var bufferName = NameProvider.GetBoundGenericBufferName(csName);
                    EmitObjCArgumentHandleLocal(csWriter, bufferName, csName, csName, owner: null,
                        ConsumedByDirectCallee(argumentDecl));
                    continue;
                }

                // ObjC-bridgeable container accessor setter (e.g., [URL], [String: URL], Set<URL>):
                // Parameter is already IntPtr (ObjC collection handle from PropertyHandler conversion).
                // Just alias to the buffer name that the P/Invoke expects.
                if (_env.MethodDecl.IsAccessor &&
                    (CdeclParamMapper.IsObjCBridgeableContainer(argumentDecl.SwiftTypeSpec, _env.TypeDatabase) ||
                     CdeclParamMapper.IsOptionalObjCBridgeableContainer(argumentDecl.SwiftTypeSpec, _env.TypeDatabase)))
                {
                    var csName = NameProvider.GetMarshallingBaseName(argumentDecl);
                    var bufferName = NameProvider.GetBoundGenericBufferName(csName);
                    csWriter.WriteLine($"IntPtr {bufferName} = {csName};");
                    continue;
                }

                // Typed buffer pointer: the runtime struct has the Swift value's layout, so the
                // wrapper reads a copy of it through the address passed in its pointer slot.
                if (_env.MethodDecl.UsesCdeclWrapper
                    && _env.BoundGenericsHandler.IsBoundGeneric(argumentDecl)
                    && MarshallingHelpers.IsTypedBufferPointer(argumentDecl.SwiftTypeSpec))
                {
                    var csName = NameProvider.GetMarshallingBaseName(argumentDecl);
                    var bufferName = NameProvider.GetBoundGenericBufferName(csName);
                    csWriter.WriteLine($"var {csName}Copy = {csName};");
                    csWriter.WriteLine($"IntPtr {bufferName} = (IntPtr)(&{csName}Copy);");
                    continue;
                }

                if (_env.BoundGenericsHandler.RequiresBoundGenericMarshalling(argumentDecl))
                {
                    var csName = NameProvider.GetMarshallingBaseName(argumentDecl);
                    var bufferName = NameProvider.GetBoundGenericBufferName(csName);

                    // Bug #8: Check if the bound generic's root type is a frozen struct projected as class
                    // (has PayloadBuffer). Non-frozen generic types (like BatchedCollectionIndex<T0>)
                    // use SwiftSafeHandle and should be marshalled via .Payload.DangerousGetHandle().
                    var rootTypeName = SwiftTypeName.FromTypeSpec((NamedTypeSpec)argumentDecl.SwiftTypeSpec);
                    if (_env.TypeDatabase.TryGetTypeRecord(rootTypeName, out var argTypeRecord) &&
                        MarshallingHelpers.IsFrozenStructProjectedAsClass(argTypeRecord))
                    {
                        // @_cdecl wrapper: Swift receives UnsafeRawPointer and does .load(as: T.self).
                        // Pass pointer TO the value (DangerousGetHandle), not the dereferenced value
                        // (PayloadBuffer.Buffer). The .load(as:) reads from the pointer location.
                        //
                        // Exception: Optional<ClassType> uses nullable pointer ABI in @_cdecl
                        // (UnsafeMutableRawPointer? — nil for .none, object pointer for .some).
                        // For these, extract the actual IntPtr value via PayloadBuffer, NOT the
                        // buffer address via DangerousGetHandle. DangerousGetHandle returns the
                        // buffer address (always non-nil), causing the Swift wrapper to treat the
                        // buffer address as an object reference → SIGSEGV.
                        if (_env.MethodDecl.UsesCdeclWrapper)
                        {
                            if (CdeclParamMapper.IsOptionalWithReferenceInner(argumentDecl.SwiftTypeSpec, _env.TypeDatabase))
                            {
                                csWriter.WriteLine($"using PayloadBuffer<IntPtr> {csName}Disposable = {csName}.PayloadBuffer;");
                                csWriter.WriteLine($"IntPtr {bufferName} = {csName}Disposable.Buffer;");
                            }
                            else
                            {
                                // SafeHandlePin brackets DangerousAddRef/DangerousRelease so a
                                // concurrent GC finalization cannot free the Swift heap payload
                                // between Payload.DangerousGetHandle() and the Swift function entry.
                                csWriter.WriteLine($"using SafeHandlePin {csName}Pin = new SafeHandlePin({csName}.Payload);");
                                csWriter.WriteLine($"IntPtr {bufferName} = {csName}Pin.Handle;");
                            }
                        }
                        // Direct CallConvSwift with a proven-wide Optional: the P/Invoke slot for
                        // this parameter is a carrier struct, decided by PInvokeEmitter from this
                        // same oracle, so the buffer local has to BE that carrier. The pointer arms
                        // around it are for paths with Swift code on the other side to dereference
                        // one; there is none here, and handing the extern a handle where it declares
                        // a value only ever produced a compile error and a member the verify-recover
                        // loop then dropped. Reached by accessors in practice — a method-shaped
                        // parameter is converted by the projection path before this runs.
                        else if (DirectOptionalAbi.TryGetDirectCarrier(
                                     _env.MethodDecl, argumentDecl.SwiftTypeSpec, _env.TypeDatabase, argumentDecl.IsInOut) is { } accessorCarrier)
                        {
                            // Setters take their new value at +1 and release it themselves, so the
                            // carrier hands the payload over instead of lending it; anything else
                            // reaching here is an ordinary borrowed argument and keeps its Destroy.
                            var carrierAccessor = ConsumedByDirectCallee(argumentDecl)
                                ? "GetCarrierBufferTransferring"
                                : "GetCarrierBuffer";
                            csWriter.WriteLine($"using PayloadBuffer<{accessorCarrier}> {csName}Disposable = {csName}.{carrierAccessor}<{accessorCarrier}>();");
                            csWriter.WriteLine($"{accessorCarrier} {bufferName} = {csName}Disposable.Buffer;");
                        }
                        // Large optional accessor params (e.g., Optional<SwiftString>) have payloads
                        // exceeding IntPtr size. PayloadBuffer<IntPtr> would truncate — use the full
                        // buffer via DangerousGetHandle instead, pinned via SafeHandlePin.
                        //
                        // Only where Swift dereferences that address: a @_cdecl wrapper (handled
                        // above), the Optional-pointer out-buffer wrapper, a free-function or
                        // wrapper-library entry, an async bridge. On pure direct dispatch the
                        // P/Invoke slot holds the Optional's own value, and a buffer address is never
                        // zero — so passing one there would make `nil` arrive as a present value
                        // whose contents are the buffer's own bytes. Those shapes are one word wide
                        // by then (a wider one either took the carrier arm above or was refused by
                        // the emission floor), so the value arm below is both correct and complete
                        // for them.
                        //
                        // Every shape that reaches here is a Swift-source frame, which takes its
                        // parameter borrowed — so no ownership transfer is emitted, unlike the arms
                        // on either side. The one member of the width oracle's set that would
                        // instead CONSUME the value is the native assembly thunk, which introduces
                        // no frame and passes the accessor's @owned convention straight back to this
                        // caller; it also dereferences nothing, so an address handed to it would be
                        // wrong twice over. It never gets one: everything IsLargeOptionalParam calls
                        // large is refused by the thunk's parameter-lowering gate, because a payload
                        // that gains a tag byte lowers to two register slots (declined as
                        // multi-slot) and every other payload has no lowering at all, after which
                        // the fallback resolves the spec to Swift.Optional's own record — a frozen
                        // STRUCT, neither of the two shapes (class, frozen simple enum) that
                        // fallback admits. The single-slot Optional the thunk does accept,
                        // Optional<class>, is exactly the one IsLargeOptionalParam declines to call
                        // large. Pinned by
                        // NativeThunkEmitterTests.ShouldEmitThunk_SetterValueIsLargeOptional_ReturnsFalse;
                        // if that goes red, this arm needs a hand-over before the thunk reaches it.
                        else if (_env.MethodDecl.IsAccessor
                                 && DirectOptionalAbi.UsesSwiftSideCarrier(_env.MethodDecl)
                                 && _env.BoundGenericsHandler.IsLargeOptionalParam(argumentDecl.SwiftTypeSpec))
                        {
                            csWriter.WriteLine($"using SafeHandlePin {csName}Pin = new SafeHandlePin({csName}.Payload);");
                            csWriter.WriteLine($"IntPtr {bufferName} = {csName}Pin.Handle;");
                        }
                        // An Optional of a generic parameter on the direct Swift-convention path (the
                        // accessor's own import, or a bridge forwarding its lowered signature). The
                        // caller has no static size for it, so Swift takes it indirectly: the slot is
                        // the Optional's address (`ptr noalias`), never its first word. A setter takes
                        // it @in and leaves the memory uninitialized, so the value is handed over;
                        // a borrowed argument keeps it. The emission floor exempts these Optionals
                        // from its width check on the strength of this arm (same predicate). A
                        // class-bound parameter is excluded: its Optional is one nullable reference
                        // Swift reads by value, which the arm below passes.
                        else if (!argumentDecl.IsInOut
                                 && WrapperValidation.IsGenericPayloadOptional(
                                     argumentDecl.SwiftTypeSpec, BaseHandler.CollectVisibleGenericParamNames(_env.MethodDecl))
                                 && !MarshallingHelpers.IsOptionalOfClassBoundGenericParameter(_env, argumentDecl.SwiftTypeSpec))
                        {
                            csWriter.WriteLine($"using SafeHandlePin {csName}Pin = new SafeHandlePin({csName}.Payload);");
                            csWriter.WriteLine($"IntPtr {bufferName} = {csName}Pin.Handle;");
                            if (ConsumedByDirectCallee(argumentDecl))
                                csWriter.WriteLine($"{csName}.Payload.MarkConsumed();");
                        }
                        else
                        {
                            csWriter.WriteLine($"using PayloadBuffer<IntPtr> {csName}Disposable = {csName}.PayloadBuffer;");
                            csWriter.WriteLine($"IntPtr {bufferName} = {csName}Disposable.Buffer;");

                            // Same +1 hand-over the carrier arm above spells as
                            // GetCarrierBufferTransferring. This arm serves whatever single-word
                            // shapes reach it, not just Optionals, so the transfer is expressed on
                            // the payload handle rather than through a typed accessor. Marking
                            // before the call is deliberate: if it throws, the value leaks instead
                            // of being destroyed a second time by a callee that may already own it.
                            if (ConsumedByDirectCallee(argumentDecl))
                                csWriter.WriteLine($"{csName}.Payload.MarkConsumed();");
                        }
                    }
                    else
                    {
                        // Non-frozen type: use handle-based marshalling, pinned via SafeHandlePin
                        // so the SafeHandle cannot be finalized between the handle access and the
                        // Swift function entry.
                        csWriter.WriteLine($"using SafeHandlePin {csName}Pin = new SafeHandlePin({csName}.Payload);");
                        csWriter.WriteLine($"IntPtr {bufferName} = {csName}Pin.Handle;");
                    }
                }
            }
        }

        /// <summary>
        /// Emits closure argument marshalling.
        /// For @convention(c) closures, converts C# delegates to unmanaged function pointers.
        /// For escaping closures, creates closure data with a thunk and GCHandle context.
        /// For optional closures, handles null by creating a zero-initialized SwiftClosureData.
        /// </summary>
        private void EmitClosureMarshalling(CSharpWriter csWriter)
        {
            var closureParams = _env.MethodDecl.CSSignature.Skip(1).Where(_env.ClosureHandler.IsClosure).ToList();
            int closureParamCount = closureParams.Count;

            foreach (var argumentDecl in closureParams)
            {
                var closureTypeSpec = _env.ClosureHandler.GetClosureTypeSpec(argumentDecl)!;
                if (!_env.ClosureHandler.IsSupportedClosure(closureTypeSpec))
                    continue;

                var csName = NameProvider.GetMarshallingBaseName(argumentDecl);
                bool isOptional = _env.ClosureHandler.IsOptionalClosure(argumentDecl.SwiftTypeSpec);

                if (_env.ClosureHandler.IsConventionC(closureTypeSpec, _env.EmissionSymbol, closureParamCount))
                {
                    var funcPtrType = _env.ClosureHandler.GetPInvokeFunctionPointerType(closureTypeSpec);

                    // A @convention(c) closure — bare or Optional — marshals through the
                    // per-method+param [ThreadStatic] slot + [UnmanagedCallersOnly] thunk. That is the
                    // AOT-safe path (no JIT trampoline) the iOS simulator requires, and the only one
                    // that takes the generic Func/Action delegates the public surface declares:
                    // Marshal.GetFunctionPointerForDelegate rejects a generic delegate type outright.
                    //
                    // A C function pointer carries no context, so Swift can always keep one past the
                    // call, Optional or not; the escaping signal cannot tell a stored callback from a
                    // synchronous one, and both come through here. The slot covers invocation during
                    // the call's dynamic extent. A single static slot is unsound under synchronous
                    // reentrancy — a callback that re-enters the same method+param would overwrite the
                    // slot the outer call still reads — so every path that writes it saves the prior
                    // occupant in a pre-try local (EmitConventionCSlotSaveDeclarations) and the
                    // trailing finally restores it (EmitFinally), restoring rather than clearing to
                    // null, which would null-deref an outer re-invocation. An absent Optional callback
                    // passes a null pointer; the slot still saves and restores around it. All of these
                    // gate on UsesConventionCThreadStaticSlot so they never drift out of sync.
                    var baseName = GetConventionCCallbackName(csName);
                    csWriter.WriteLine($"{baseName}_del = {csName};");
                    csWriter.WriteLine(isOptional
                        ? $"var {csName}FuncPtr = {csName} != null ? ({funcPtrType}){baseName}_ptr : null;"
                        : $"var {csName}FuncPtr = ({funcPtrType}){baseName}_ptr;");
                }
                else if (_env.ClosureHandler.IsAsyncClosure(closureTypeSpec)
                         && _env.ClosureHandler.IsBaselineAsyncClosure(closureTypeSpec))
                {
                    // Baseline async closures (throwing and non-throwing) share a
                    // state-based pattern: the state type holds the user's async
                    // delegate, and we pass (context, startFunc) to Swift. Non-baseline
                    // async closures never reach this branch — IsSupportedClosure rejects
                    // them upstream (no path both compiles and awaits the Task), so the
                    // member is skipped/tombstoned before emission.
                    ClosureEmitter.EmitAsyncThrowingClosureMarshallingSetup(
                        csWriter,
                        _env.MethodDecl.Name,
                        csName,
                        closureTypeSpec,
                        _env.ClosureHandler,
                        _env.EmissionSymbol);
                }
                else if (_env.ClosureHandler.RequiresThunk(closureTypeSpec, _env.EmissionSymbol, closureParamCount))
                {
                    if (_env.MethodDecl.HasCdeclClosureMarshalling)
                    {
                        // Cdecl wrapper (standalone or @_cdecl inline): just allocate the GCHandle if closure is non-null.
                        // The call-argument mapping (MethodSignature) handles passing func ptr and context.
                        if (_env.MethodDecl.IsStoredClosurePropertySetter && !isOptional)
                            csWriter.WriteLine($"ArgumentNullException.ThrowIfNull({csName});");
                        if (isOptional)
                        {
                            csWriter.WriteLine($"if ({csName} != null)");
                            csWriter.Indent++;
                            csWriter.WriteLine($"{csName}Handle = GCHandle.Alloc({csName});");
                            csWriter.Indent--;
                        }
                        else
                        {
                            csWriter.WriteLine($"{csName}Handle = GCHandle.Alloc({csName});");
                        }
                    }
                    else
                    {
                        // Legacy SwiftClosureData path (for async methods with non-async closures,
                        // and for didReceiveData-shape streaming callbacks). For escaping shapes we
                        // wrap the GCHandle in an `_SBClosureCtx` ARC box via the runtime helper
                        // so Swift's release of the closure frees the handle exactly once. The box
                        // pointer falls back to the raw GCHandle pointer when the runtime dylib is
                        // not packaged — preserving prior behaviour (leak rather than crash).
                        var callbackName = ClosureHandler.GetCallbackFunctionName(_env.MethodDecl.Name, argumentDecl.Name, _env.EmissionSymbol);
                        bool legacyEscaping = WrapperValidation.IsEffectivelyEscaping(
                            closureTypeSpec, argumentDecl.SwiftTypeSpec, _env.ClosureHandler, _env.MethodDecl);

                        if (isOptional)
                        {
                            // Optional escaping closure - handle null case with zero-initialized SwiftClosureData
                            csWriter.WriteLine($"SwiftClosureData {csName}Closure;");
                            csWriter.WriteLine($"if ({csName} != null)");
                            csWriter.WriteLine("{");
                            csWriter.Indent++;
                            csWriter.WriteLine($"{csName}Handle = GCHandle.Alloc({csName});");
                            if (legacyEscaping)
                            {
                                csWriter.WriteLine($"{csName}Box = SwiftClosureMarshaller.TryAllocateBoxedContext(GCHandle.ToIntPtr({csName}Handle));");
                                csWriter.WriteLine($"{csName}Closure = new SwiftClosureData((IntPtr)s_{callbackName}, {csName}Box != IntPtr.Zero ? {csName}Box : GCHandle.ToIntPtr({csName}Handle));");
                            }
                            else
                            {
                                csWriter.WriteLine($"{csName}Closure = new SwiftClosureData((IntPtr)s_{callbackName}, GCHandle.ToIntPtr({csName}Handle));");
                            }
                            csWriter.Indent--;
                            csWriter.WriteLine("}");
                            csWriter.WriteLine("else");
                            csWriter.WriteLine("{");
                            csWriter.Indent++;
                            csWriter.WriteLine($"{csName}Closure = default; // Zero-initialized = nil in Swift");
                            csWriter.Indent--;
                            csWriter.WriteLine("}");
                        }
                        else if (legacyEscaping)
                        {
                            csWriter.WriteLines($"""
                                {csName}Handle = GCHandle.Alloc({csName});
                                {csName}Box = SwiftClosureMarshaller.TryAllocateBoxedContext(GCHandle.ToIntPtr({csName}Handle));
                                var {csName}Closure = new SwiftClosureData((IntPtr)s_{callbackName}, {csName}Box != IntPtr.Zero ? {csName}Box : GCHandle.ToIntPtr({csName}Handle));
                                """);
                        }
                        else
                        {
                            csWriter.WriteLines($"""
                                {csName}Handle = GCHandle.Alloc({csName});
                                var {csName}Closure = new SwiftClosureData((IntPtr)s_{callbackName}, GCHandle.ToIntPtr({csName}Handle));
                                """);
                        }
                    }
                }
            }
        }

        /// <summary>
        /// Emits type conversions for parameters that use idiomatic .NET types.
        /// Uses projection-first approach: tries TypeProjectionFactory, falls back to inline code.
        /// </summary>
        private void EmitTypeConversions(CSharpWriter csWriter)
        {
            // Floored enum cases held in a container parameter are refused before any parameter is
            // converted, so a refusal leaves no Swift container built for an earlier one. An accessor's
            // parameters are already raw: its property or subscript refuses them in its public body.
            if (!_env.MethodDecl.IsAccessor)
            {
                var snapshotCommits = new List<string>();
                foreach (var argumentDecl in _env.MethodDecl.CSSignature.Skip(1))
                    SimpleEnumCaseFloors.EmitContainedValueRefusal(csWriter, argumentDecl.SwiftTypeSpec,
                        NameProvider.GetCSharpParameterName(argumentDecl), NameProvider.GetMarshallingBaseName(argumentDecl),
                        _env.TypeDatabase, snapshotCommits);
                foreach (var commit in snapshotCommits)
                    csWriter.WriteLine(commit);
            }

            // Skip type conversions for property accessors — property wrapper handles conversion
            // EXCEPT Optional-existential parameters which need container extraction here
            // (but NOT for @_cdecl setters — PropertyHandler.EmitSetter handles marshalling).
            // An @objc-protocol existential is the exception-to-the-exception: its setter accessor
            // takes the projected single value (not the decomposed container + hasValue pair), so the
            // projection must run HERE to declare the {name}Buffer IntPtr the P/Invoke call consumes —
            // PropertyHandler.EmitSetterBody just delegates `set => {method}(value)` for it.
            if (_env.MethodDecl.IsAccessor)
            {
                foreach (var argumentDecl in _env.MethodDecl.CSSignature.Skip(1))
                {
                    if (_env.ExistentialHandler.IsOptionalExistential(argumentDecl.SwiftTypeSpec) &&
                        !_env.ClosureHandler.IsOptionalClosure(argumentDecl.SwiftTypeSpec) &&
                        (!_env.MethodDecl.UsesCdeclPropertyWrapper ||
                         ExistentialHandler.IsObjCProtocolExistentialSpec(argumentDecl.SwiftTypeSpec, _env.TypeDatabase)))
                        TryEmitParameterConversionViaProjection(csWriter, argumentDecl);
                }
                return;
            }

            foreach (var argumentDecl in _env.MethodDecl.CSSignature.Skip(1))
            {
                if (!MarshallingHelpers.IsConvertibleType(argumentDecl.SwiftTypeSpec) &&
                    !_env.ExistentialHandler.IsOptionalExistential(argumentDecl.SwiftTypeSpec) &&
                    !_env.TypeConversionHandler.HasNativeTypeRemapping(argumentDecl.SwiftTypeSpec))
                    continue;
                if (_env.ClosureHandler.IsOptionalClosure(argumentDecl.SwiftTypeSpec))
                    continue;

                TryEmitParameterConversionViaProjection(csWriter, argumentDecl);
            }
        }

        /// <summary>
        /// Emits existential container marshalling for @_cdecl wrapper methods.
        /// Creates the container, copies it to a heap allocation, and creates an IntPtr pointer.
        /// Must be called AFTER EmitExistentialHeapDeclarations (which declares the void* heap
        /// variables) and AFTER EmitTryBlockStart (so the allocation is inside the try block
        /// for cleanup in finally).
        /// </summary>
        private void EmitExistentialContainerMarshalling(CSharpWriter csWriter)
        {
            if (!_env.MethodDecl.UsesCdeclWrapper)
                return;

            // For async methods the cleanup is owned by the typed holder's Cleanup() (see
            // ExistentialContainerHeap in AsyncHelpers.cs). Each heap buffer is appended to the
            // holder's ExistentialHeaps list in marshalling order; the callback frees them.
            bool isAsync = _requiresSwiftAsync;

            foreach (var arg in _env.MethodDecl.CSSignature.Skip(1)
                .Where(a => _env.ExistentialHandler.IsExistential(a.SwiftTypeSpec)))
            {
                var protocolList = _env.ExistentialHandler.ToProtocolListTypeSpec(arg.SwiftTypeSpec);
                if (protocolList == null || !_env.ExistentialHandler.IsSupportedExistential(protocolList))
                    continue;
                var containerType = _env.ExistentialHandler.GetPInvokeExistentialType(protocolList);
                var publicType = _env.ExistentialHandler.GetPublicExistentialType(protocolList);
                var csName = NameProvider.GetMarshallingBaseName(arg);
                // GetOrCreate only works for single-protocol (EC1) interfaces.
                // Zero-witness (EC0) boxes the plain value; well-known types (AnyError) and
                // compositions (EC2+) use the direct cast.
                bool owningCandidate = IsOwningExistentialCandidate(protocolList);
                bool zeroWitness = ExistentialHandler.IsZeroWitnessExistential(protocolList, _env.TypeDatabase);
                var objcNativeInterface = owningCandidate ? _env.ExistentialHandler.GetObjCNativeInterface(protocolList) : null;
                if (objcNativeInterface != null)
                {
                    // A protocol declared in Objective-C: Swift loads the existential from the
                    // buffer's first word, which is the value's own object pointer, borrowed for the
                    // call (owns stays false, so the buffer is only freed). The value is the keep-alive.
                    csWriter.WriteLine($"var {csName}Container = new Swift.Runtime.ExistentialContainer1 {{ Payload0 = {ExistentialHandler.ObjCNativeArgumentHandle(csName, csName)} }};");
                    csWriter.WriteLine($"{csName}KeepAlive = {csName};");
                }
                else if (owningCandidate && ExistentialHandler.IsAnyObjectExistential(protocolList, _env.TypeDatabase))
                {
                    // AnyObject: the cell Swift reads is the class reference in the first word, which
                    // the factory resolves from the C# value and borrows (owns stays false, so the
                    // buffer is only freed); the value is the keep-alive across the call.
                    csWriter.WriteLine($"var {csName}Container = {ExistentialHandler.AnyObjectArgumentFactory}({csName}, out {csName}Owns, out {csName}KeepAlive);");
                }
                else if (owningCandidate)
                {
                    // Auto-wrap fallback only when we actually emit a proxy class for the protocol.
                    // Protocols with no generated {Protocol}Proxy class — those projecting to publicType
                    // "object", the runtime's coding markers (ISwiftEncodable/ISwiftDecodable), and
                    // protocols without TypeRecords — get no wrap fallback: `new EncodableProxy(...)`
                    // would produce CS0246.
                    string? proxyClassName = null;
                    if (publicType != "object" &&
                        _env.ExistentialHandler.AllProtocolsHaveTypeRecords(protocolList) &&
                        _env.ExistentialHandler.TryGetFilteredProxyClassName(protocolList, out var filteredProxy))
                    {
                        var qualifiedProxy = _env.ExistentialHandler.QualifyProxyClassName(filteredProxy, protocolList);
                        // CONSUME gate: when the proxy class is not present in the output — name-suppressed
                        // (EveryProtocol conformance not emitted) OR structurally never emitted (a Self/AT
                        // protocol, reachable here as a CONSTRAINED `any P<X>` whose public type stays the
                        // generic interface, not `object`) — drop the wrap fallback so GetOrCreate uses the
                        // no-fallback overload. The member stays — a Swift-vended conformer still round-trips
                        // through its own witness table. Replaces the retired generate-then-strip
                        // wrap-fallback downgrade post-pass.
                        var proxyEmitted =
                            !_env.ExistentialHandler.IsProxyNameSuppressed(filteredProxy, qualifiedProxy, _emissionContext) &&
                            !_env.ExistentialHandler.IsProxyStructurallyNeverEmitted(protocolList);
                        if (proxyEmitted)
                            proxyClassName = qualifiedProxy;
                        // The degrade tracks the reverse carrier, not the class: a forward-only proxy keeps
                        // its wrap fallback (its C#-implementation constructor fails fast with a clear
                        // message), but it cannot carry a C#-authored conformer to Swift either.
                        if (!proxyEmitted || _env.ExistentialHandler.IsForwardOnlyProxyReference(protocolList, _emissionContext))
                        {
                            // Persist the CONSUME degrade: this parameter accepts only Swift-vended
                            // conformers (no reverse carrier for a C#-authored one). Multiple degraded params
                            // on one method dedup to a single method-level row (FromMethod identity).
                            SuppressedProxyReporting.Record(_env.MethodDecl, SuppressedProxyReporting.Site.ConsumeDegraded, qualifiedProxy);
                            // Flag the owning method so EmitMethod injects the warning-level SB0008 marker.
                            _emissionContext?.RecordConsumeDegradedMember(_env.MethodDecl);
                        }
                    }
                    // Thread the runtime owns-bit out of GetOrCreate (declared before the try
                    // by EmitExistentialHeapDeclarations) so the finally / async holder destroys ONLY
                    // a freshly boxed value conformer's +1, never a borrowed proxy container. Also
                    // thread out the keep-alive proxy (change 4): the finally / async holder pins it
                    // across the native call so an auto-wrapped proxy cannot be finalized — releasing
                    // R0 — while Swift is still reading the borrowed container.
                    // A setter writing weak/unowned storage takes no reference on the conformer box,
                    // so an auto-wrapped carrier has to be rooted by the caller's implementation
                    // instead of by Swift's liveness — otherwise the next collection finalizes the
                    // proxy, releases the box's only +1, and the slot goes nil/dangling while the
                    // consumer still holds their implementation.
                    var consumerOwnsCarrier = NonRetainingSinkLane.ConsumerOwnsCarrier(_env.MethodDecl, arg);
                    var factoryMethod = NonRetainingSinkLane.FactoryMethodName(consumerOwnsCarrier, proxyClassName != null);
                    var proxyOwnershipArg = NonRetainingSinkLane.ProxyOwnershipArgument(consumerOwnsCarrier);
                    var createExpr = proxyClassName != null
                        ? $"Swift.Runtime.ExistentialContainerFactory.{factoryMethod}<{publicType}>({csName}, static __v => new {proxyClassName}(__v{proxyOwnershipArg}), out {csName}Owns, out {csName}KeepAlive)"
                        : $"Swift.Runtime.ExistentialContainerFactory.GetOrCreate<{publicType}>({csName}, out {csName}Owns, out {csName}KeepAlive)";
                    if (ExistentialHandler.IsObjCProtocolExistentialSpec(arg.SwiftTypeSpec, _env.TypeDatabase))
                    {
                        // A Swift-declared @objc protocol: Swift loads the existential from the
                        // buffer's first word, one object pointer with no witness table. A Swift object
                        // (a generated class, or a proxy over a Swift-vended conformer) lends its own
                        // pointer, borrowed for the call, as the optional lane's
                        // GetObjCAutoWrapBufferStatements does; boxing it would look up a Swift
                        // conformance descriptor an @objc protocol does not export, and throw. Only a
                        // plain managed implementation goes through the factory, which wraps it in
                        // the protocol's proxy.
                        var swiftObj = $"{csName}SwiftObj";
                        csWriter.WriteLine($"Swift.Runtime.ExistentialContainer1 {csName}Container;");
                        csWriter.WriteLine($"if ({csName} is Swift.Runtime.ISwiftObject {swiftObj})");
                        csWriter.WriteLine("{");
                        csWriter.WriteLine($"    {csName}Container = new Swift.Runtime.ExistentialContainer1 {{ Payload0 = global::Swift.Runtime.SwiftHandleGuard.GetLiveHandle({swiftObj}) }};");
                        csWriter.WriteLine($"    {csName}KeepAlive = {swiftObj};");
                        csWriter.WriteLine("}");
                        csWriter.WriteLine("else");
                        csWriter.WriteLine("{");
                        csWriter.WriteLine($"    {csName}Container = {createExpr};");
                        csWriter.WriteLine("}");
                    }
                    else
                    {
                        csWriter.WriteLine($"var {csName}Container = {createExpr};");
                    }
                }
                else if (zeroWitness)
                {
                    // A zero-witness existential projects to `object`: the caller hands in a plain C#
                    // value (string, long, a generated wrapper, ...), which never implements
                    // ISwiftExistentialConvertible, so the borrowed cast below would throw
                    // InvalidCastException on every call. Box builds a fresh container at +1 instead;
                    // the owns-bit is raised only once the heap holds it, so a throw from Box leaves
                    // nothing to destroy.
                    csWriter.WriteLine($"var {csName}Container = Swift.Runtime.ExistentialContainer0.Box({csName});");
                }
                else
                    csWriter.WriteLine($"var {csName}Container = ((Swift.Runtime.ISwiftExistentialConvertible<{containerType}>){csName}).GetExistentialContainer();");
                csWriter.WriteLine($"{csName}Heap = NativeMemory.Alloc((nuint)Unsafe.SizeOf<{containerType}>());");
                csWriter.WriteLine($"Unsafe.Copy({csName}Heap, ref {csName}Container);");
                if (zeroWitness)
                    csWriter.WriteLine($"{csName}Owns = true;");
                csWriter.WriteLine($"IntPtr {csName}Ptr = (IntPtr){csName}Heap;");

                if (isAsync)
                {
                    // The foreground finally is skipped for async; the holder carries the owns-bit
                    // + witness count so the callback cleanup runs the existential destroy after
                    // the continuation drains the @in_guaranteed buffer. BOTH holders also carry the
                    // keep-alive reference (change 4) so the GCHandle-rooted holder keeps R0 alive
                    // across the suspension (the async analog of the synchronous GC.KeepAlive): the
                    // owning-candidate path pins the GetOrCreate-boxed proxy local, the EC2+/well-known
                    // borrowed path pins the parameter itself (owns=false — it never boxed a +1). The
                    // zero-witness box owns its +1 and references nothing managed, so it pins nothing.
                    var witnessTableCount = ExistentialHandler.GetNonMarkerProtocols(protocolList, _env.TypeDatabase).Count;
                    var holderCtor = owningCandidate
                        ? $"new ExistentialContainerHeap((IntPtr){csName}Heap, {csName}Owns, {witnessTableCount}, {csName}KeepAlive)"
                        : zeroWitness
                            ? $"new ExistentialContainerHeap((IntPtr){csName}Heap, {csName}Owns, {witnessTableCount}, null)"
                            : $"new ExistentialContainerHeap((IntPtr){csName}Heap, false, {witnessTableCount}, {csName})";
                    csWriter.WriteLine($"_asyncCallHolder.ExistentialHeaps.Add({holderCtor});");
                }
            }
        }

        /// <summary>
        /// Emits Arc.Retain for array parameters in constructors without @_cdecl wrappers.
        /// When a constructor stores an array parameter (e.g., variadic init), Swift expects
        /// @owned semantics (caller transfers ownership). Without a @_cdecl wrapper, the C#
        /// 'using var' blocks dispose the temporary SwiftArray after the P/Invoke, freeing
        /// the data Swift stored. The retain ensures the array survives disposal with a net
        /// +1 retain count that Swift owns.
        /// </summary>
        private void EmitArrayOwnershipRetain(CSharpWriter csWriter)
        {
            // Only needed for constructors without @_cdecl wrappers (direct CallConvSwift dispatch).
            // @_cdecl wrappers handle ownership transfer in the Swift wrapper code.
            if (_env.MethodDecl.UsesCdeclConstructorWrapper)
                return;

            foreach (var arg in _env.MethodDecl.CSSignature.Skip(1))
            {
                if (MarshallingHelpers.IsSwiftArray(arg.SwiftTypeSpec))
                {
                    // A parameter the ownership oracle already recognizes as consumed had its +1
                    // minted by the marshal plan's hand-over. Repeating it here would leave a second
                    // count outstanding after the callee consumes one and the transient wrapper
                    // releases the other — a leak of the array storage on every call.
                    if (ConsumedByDirectCallee(arg))
                        continue;

                    var csName = NameProvider.GetMarshallingBaseName(arg);
                    csWriter.WriteLine($"global::Swift.Runtime.Arc.Retain({csName}Buffer);");
                }
            }
        }

        /// <summary>
        /// Tries to emit parameter conversion via the projection factory.
        /// Returns true if the projection handled the parameter, false if fallback is needed.
        /// </summary>
        private bool TryEmitParameterConversionViaProjection(CSharpWriter csWriter, ArgumentDecl argumentDecl)
        {
            var projection = s_projectionFactory.Project(argumentDecl.SwiftTypeSpec,
                _env.NewProjectionContext(isParameter: true, genericContext: _genericContext, parentTypeDecl: _env.ParentDecl as TypeDecl));
            if (projection == null)
                return false;

            // CONSUME degrade (collection surface): a container/optional parameter whose existential
            // element's proxy was suppressed drops its per-element `static __v => new {Proxy}(__v)` wrap
            // fallback inside the leaf ExistentialProjection, which owns no decl; a forward-only element
            // proxy keeps the fallback but cannot carry a C#-authored conformer. Record the decline against
            // the owning method here — the SCALAR existential param path already records at its own site
            // (EmitExistentialContainerMarshalling). Property/subscript ACCESSOR methods are recorded by
            // their owning handlers (PropertyHandler / SubscriptHandler); skip them to avoid a duplicate row.
            if (!_env.MethodDecl.IsAccessor && !_env.MethodDecl.IsSubscriptAccessor)
                foreach (var proxyName in SuppressedProxyProjectionWalk.CollectConsumeDegradedProxyNames(projection))
                {
                    SuppressedProxyReporting.Record(_env.MethodDecl, SuppressedProxyReporting.Site.ConsumeDegraded, proxyName);
                    // Flag the owning method so EmitMethod injects the warning-level SB0008 marker.
                    _emissionContext?.RecordConsumeDegradedMember(_env.MethodDecl);
                }

            var csName = NameProvider.GetMarshallingBaseName(argumentDecl);
            if (LiveHandleExpressions.PassesBorrowedObjectPointer(projection))
                _borrowedObjectArgumentNames.Add(csName);

            // B12: ObjC optional inner — extract Handle directly instead of using projection.
            //
            // Delegate to MarshallingHelpers.IsOptionalObjCBridged so this gate uses the SAME
            // precedence rule as TypeProjectionFactory (TypeRecord-first; auto-bridge fallback
            // gated on IsOptionalFallbackModule + HasObjCClassPrefix). The module-name
            // heuristic alone misclassifies plain Swift classes whose ABI printedName uses an
            // umbrella re-export module — e.g., `RealityKit.Entity` for a class that lives
            // in RealityFoundation — and emits `<param>?.Handle ?? IntPtr.Zero` for a class
            // that has no Handle property (only .Payload), producing CS1061. ObjCRooted
            // classes use SwiftOptional<T> ABI, not nullable pointer, so they are
            // intentionally excluded by IsOptionalObjCBridged.
            //
            // An Apple NS_STRING_ENUM inner is deliberately NOT taken by this bypass: its .NET
            // projection is a C# enum with no Handle (and, being a value type, no `?.` to apply),
            // so the direct extraction produces CS0023/CS1061. The gate is placed here rather than
            // in IsOptionalObjCBridged because that predicate must keep answering the same question
            // as TypeProjectionFactory — which DOES project Optional<typed enum> as an
            // OptionalProjection over an ObjCBridgeableProjection. Falling through hands the
            // parameter to that projection, which converts through {Enum}Extensions.GetConstant.
            if (projection is OptionalProjection &&
                !MarshallingHelpers.IsOptionalAppleTypedEnum(argumentDecl.SwiftTypeSpec, _env.TypeDatabase) &&
                MarshallingHelpers.IsOptionalObjCBridged(argumentDecl.SwiftTypeSpec, _env.TypeDatabase))
            {
                var bufferName = NameProvider.GetBoundGenericBufferName(csName);
                // This bypass reads the handle straight off the managed wrapper, which keeps owning
                // the object — so against a callee that consumes its argument the pointer arrives at
                // +0 and the callee's release takes a count nobody transferred. Retained
                // isa-dispatched, since an NSObject-rooted payload needs objc_retain rather than
                // swift_retain, and null-tolerant so the nil arm stays IntPtr.Zero.
                // A disposed wrapper is refused rather than passed as nil.
                var liveOrNil = LiveHandleExpressions.ObjCOptionalArgument(csName);
                EmitObjCArgumentHandleLocal(csWriter, bufferName, liveOrNil, csName, owner: csName,
                    ConsumedByDirectCallee(argumentDecl));
                return true;
            }

            // Optional @objc protocol existential — auto-wrap a plain managed conformer.
            //
            // `(any P)?` for an @objc protocol is a single nullable ObjC object pointer (nil =
            // IntPtr.Zero). A Swift-vended conformer borrows its live ISwiftObject handle; a plain
            // managed conformer is auto-wrapped into the EveryProtocol proxy and passed as the proxy's
            // sole object pointer (ExistentialContainer1.Payload0), which Swift reconstructs into
            // `any P` and dispatches back into the C# implementation. The freshly-built proxy is pinned
            // across Swift's borrow by a post-call GC.KeepAlive (EmitObjCExistentialConformerKeepAlive),
            // recorded here by parameter name. Gated to SYNCHRONOUS methods: a foreground GC.KeepAlive
            // cannot span an async suspension, and an @objc existential parameter is @guaranteed across
            // the whole async call — so an async @objc-conformer parameter keeps the fail-closed
            // reverse-direction guard below (Swift-vended values still round-trip). The buffer name
            // ({csName}Buffer) matches the P/Invoke argument the PInvokeEmitter emits for an optional
            // existential, so the call site resolves it directly.
            if (!_requiresSwiftAsync &&
                projection is OptionalProjection { InnerProjection: ExistentialProjection { IsObjCExistential: true } objcAutoWrapInner } &&
                objcAutoWrapInner.CanAutoWrapObjCConformer)
            {
                var bufferName = NameProvider.GetBoundGenericBufferName(csName);
                csWriter.WriteLine($"object? {csName}KeepAlive = null;");
                csWriter.WriteLine($"IntPtr {bufferName};");
                csWriter.WriteLine($"if ({csName} is {{ }} {csName}Val)");
                csWriter.WriteLine("{");
                csWriter.Indent++;
                MarshalPlanRenderer.RenderStatements(csWriter,
                    objcAutoWrapInner.GetObjCAutoWrapBufferStatements(
                        $"{csName}Val", bufferName, $"{csName}KeepAlive",
                        NonRetainingSinkLane.ConsumerOwnsCarrier(_env.MethodDecl, argumentDecl)));
                csWriter.Indent--;
                csWriter.WriteLine("}");
                csWriter.WriteLine("else");
                csWriter.WriteLine("{");
                csWriter.Indent++;
                csWriter.WriteLine($"{bufferName} = IntPtr.Zero;");
                csWriter.Indent--;
                csWriter.WriteLine("}");
                _objcConformerKeepAliveNames.Add(csName);
                return true;
            }

            // Check if Optional param needs DangerousGetHandle override.
            // @_cdecl wrappers receive all Optional value-type params as UnsafeRawPointer
            // and call .load(as: Optional<T>.self) — they need a POINTER to the buffer,
            // not the dereferenced value. PayloadBuffer<IntPtr>.Buffer dereferences, giving
            // the raw value bytes which Swift misinterprets as a pointer → misaligned crash.
            // Exception: Optional<Class/ObjC> uses nullable pointer ABI (nil/pointer value).
            //
            // Also covers large Optionals (String, URL, structs ≥ 8B) and Optional<Protocol>
            // where ExistentialContainer (40+ bytes) would be truncated to 8 bytes.
            if (projection is OptionalProjection optProjForHandle)
            {
                bool isLargeOpt = _env.BoundGenericsHandler.IsLargeOptionalParam(argumentDecl.SwiftTypeSpec);
                bool isOptProtocol = _env.BoundGenericsHandler.IsLargeOptionalProtocolParam(argumentDecl.SwiftTypeSpec);
                bool needsLargeOptOverride = (isLargeOpt || isOptProtocol) &&
                    (_env.MethodDecl.HasOptionalPointerWrapper || _env.MethodDecl.UsesWrapperLibrary ||
                     _env.MethodDecl.IsAsync || _requiresOpaqueReturnWrapper);

                // @_cdecl wrapper: ALL non-reference Optional params need DangerousGetHandle
                // because Swift receives UnsafeRawPointer and calls .load(as: Optional<T>.self).
                bool needsCdeclOptOverride = _env.MethodDecl.UsesCdeclWrapper &&
                    !CdeclParamMapper.IsOptionalWithReferenceInner(argumentDecl.SwiftTypeSpec, _env.TypeDatabase);

                // Raw CallConvSwift with Optional<generic-param> inner: Swift ABI passes generic
                // Optionals indirectly (size unknown at caller). C# must pass the buffer ADDRESS,
                // not the dereferenced first IntPtr — otherwise Swift treats the heap-pointer
                // value as a buffer pointer and reads the inner instance's first 8 bytes
                // (typically a class type-metadata word) into the receiving slot.
                bool needsGenericOptOverride =
                    optProjForHandle.InnerProjection is BlittableProjection blitInner
                    && blitInner.IsGenericParameter
                    // ...unless the generic parameter is class-bound: its Optional is one nullable
                    // pointer Swift reads directly, so the single-word load below is the value.
                    && !(!_env.MethodDecl.UsesCdeclWrapper && !_env.MethodDecl.HasOptionalPointerWrapper
                         && !_env.MethodDecl.UsesWrapperLibrary && !_env.MethodDecl.IsAsync && !_requiresOpaqueReturnWrapper
                         && !argumentDecl.IsInOut
                         && MarshallingHelpers.IsOptionalOfClassBoundGenericParameter(_env, argumentDecl.SwiftTypeSpec));

                if (needsLargeOptOverride || needsCdeclOptOverride || needsGenericOptOverride)
                {
                    projection = new OptionalProjection(optProjForHandle.InnerProjection, optProjForHandle.IsExistentialInner, useDangerousGetHandle: true);
                }
                // Direct CallConvSwift with no Swift-side carrier: none of the pointer routes above
                // apply, because there is no Swift code on the other side to dereference a pointer.
                // The value must travel in registers, so it needs a carrier wide enough to hold all
                // of them — the default single-word load would send only the first.
                else if (DirectOptionalAbi.TryGetDirectCarrier(
                             _env.MethodDecl, argumentDecl.SwiftTypeSpec, _env.TypeDatabase, argumentDecl.IsInOut) is { } paramCarrier)
                {
                    projection = new OptionalProjection(
                        optProjForHandle.InnerProjection, optProjForHandle.IsExistentialInner, carrierTypeName: paramCarrier);
                }

                // Raw CallConvSwift Optional<generic-param> uses Swift @in (callee-destroyed)
                // convention. After PInvoke the buffer is deinitialized, so the SwiftOptional
                // must skip its normal VWT Destroy to avoid double-releasing class fields.
                //
                // Every Swift-side wrapper path (@_cdecl, optional-pointer, async harness, opaque
                // return, wrapper library) reads the C# buffer with `.pointee` / `.load(as:)` —
                // copy semantics, NOT @in — so the caller still owns the value and full Dispose
                // must run. Likewise, `inout Optional<T>` is `@inout` (caller-owned, with writeback),
                // not callee-destroyed.
                bool routesViaSwiftWrapper =
                    _env.MethodDecl.UsesCdeclWrapper ||
                    _env.MethodDecl.HasOptionalPointerWrapper ||
                    _env.MethodDecl.UsesWrapperLibrary ||
                    _env.MethodDecl.IsAsync ||
                    _requiresOpaqueReturnWrapper;

                if (needsGenericOptOverride && !routesViaSwiftWrapper && !argumentDecl.IsInOut)
                {
                    _inConventionOptionalNames.Add(csName);
                }
            }

            // Accessor setter with ObjC bridge container: parameter is already IntPtr (ObjC handle).
            // Just alias it to {name}Buffer for the P/Invoke call naming convention.
            if (_env.MethodDecl.IsAccessor && projection.UsesObjCContainerBridge &&
                (projection is ArrayProjection or DictionaryProjection or SetProjection or OptionalProjection))
            {
                csWriter.WriteLine($"IntPtr {csName}Buffer = {csName};");
                return true;
            }

            if (projection is OptionalProjection && _env.ExistentialHandler.IsOptionalExistential(argumentDecl.SwiftTypeSpec))
                _borrowedOptionalExistentialNames.Add(csName);

            var plan = projection.GetParameterPlan(csName);

            // @_cdecl wrapper: collection params (Array, Dictionary, Set) pass a pointer to the
            // container value via UnsafeRawPointer. Swift does .load(as: T.self) from the pointer.
            // Use DangerousGetHandle (pointer TO value) instead of PayloadBuffer (dereferenced value).
            // Exception: ObjC bridge containers already produce the correct handle expression
            // (e.g., NSArray.Handle) — the SwiftArray override would generate invalid code.
            if (_env.MethodDecl.UsesCdeclWrapper &&
                (projection is ArrayProjection or DictionaryProjection or SetProjection) &&
                !projection.UsesObjCContainerBridge)
            {
                // Async hand-off: when the wrapper is async, the SwiftArray/Set/Dictionary's
                // 'using var' would dispose the buffer when the foreground wrapper returns
                // tcs.Task — before the Swift continuation finishes reading the buffer on
                // its own thread. Hoist the container into the per-call AsyncDeferredDisposeList
                // (allocated by EmitAsync) so it's disposed by the holder cleanup loop after
                // the Swift continuation completes.
                string? deferredListName = _env.MethodDecl.IsAsync
                    ? "_asyncDeferredList"
                    : null;
                CdeclMarshallingHelper.RenderWithHandleOverride(csWriter, plan, csName, deferredListName);
                return true;
            }

            // SwiftString ABI decomposition for @_cdecl constructor/method wrappers (Finding 56d
            // string by-value fast path): build the transient Swift String directly into a 16-byte
            // STACK buffer via EphemeralSwiftString instead of the heap SwiftString + SafeHandle +
            // PayloadBuffer the general parameter path (plan.SetupStatements) would allocate. The
            // two extracted words are byte-identical to the heap path's {csName}Disposable.Buffer
            // (same SBW_SwiftString_Create output), the borrowed (+0) value lives across the call,
            // and the +1 is released by the `using` Dispose (SBW_SwiftString_Destroy) exactly once —
            // identical ABI and lifetime, no observable change. The local variable names
            // ({csName}_w0, {csName}_w1) match the P/Invoke parameter names emitted by PInvokeEmitter,
            // so GetCallArgumentString returns them directly; the heap setup is intentionally skipped
            // because the decompose path never references {csName}Disposable.
            if (MarshallingHelpers.ShouldDecomposeStringForCdecl(_env.MethodDecl, argumentDecl))
            {
                csWriter.WriteLine($"using var {csName}Swift = new SwiftString.EphemeralSwiftString({csName});");
                csWriter.WriteLine($"var {csName}Buf = {csName}Swift.Buffer;");
                csWriter.WriteLine($"nint {csName}_w0 = Unsafe.As<SwiftString.Buffer, nint>(ref {csName}Buf);");
                csWriter.WriteLine($"nint {csName}_w1 = Unsafe.Add(ref Unsafe.As<SwiftString.Buffer, nint>(ref {csName}Buf), 1);");
                return true;
            }

            MarshalPlanRenderer.RenderStatements(csWriter, plan.SetupStatements);

            // BufferRef points into this owning SwiftString's pinned native payload.
            // Only a synchronous public ref projection can receive post-call conversion.
            if (!_env.MethodDecl.IsAsync && argumentDecl.IsInOut &&
                _wrapperSignature.Parameters.Any(p => p.Name == csName && p.modifier == "ref" &&
                    p.TypeString() == projection.PublicType))
            {
                if (projection is StringProjection)
                    _stringInoutWritebacks.Add(new MarshalStatement.Line($"{csName} = {csName}Swift.ToString();"));
                else if (projection is OptionalProjection { InnerProjection: StringProjection } &&
                    _env.MethodDecl.UsesCdeclMethodWrapper && !_env.MethodDecl.IsConstructor)
                {
                    // The cdecl wrapper writes back into the owning Optional buffer.
                    // Some returns an independent SwiftString copy, which must be disposed
                    // even if its conversion throws. Direct/async Optional carriers have
                    // separate contracts and do not acquire this writeback by inference.
                    var names = new SyntheticNameScope(_wrapperSignature.Parameters.Select(p => p.Name)
                        .Append(ReturnLocalName));
                    var valueName = names.Reserve($"__{NameProvider.StripVerbatimPrefix(csName)}InoutValue");
                    _stringInoutWritebacks.Add(new MarshalStatement.Block($"if ({csName}Swift.HasValue)", new()
                    {
                        new MarshalStatement.Using("var", valueName, $"{csName}Swift.Some"),
                        new MarshalStatement.Line($"{csName} = {valueName}.ToString();")
                    }));
                    _stringInoutWritebacks.Add(new MarshalStatement.Block("else", new()
                    {
                        new MarshalStatement.Line($"{csName} = null;")
                    }));
                }
            }

            // Swift takes an initializer's value parameters, and every parameter of a setter,
            // @owned — the callee releases what it was handed. The plan's setup read the lowered
            // value out of a wrapper that still owns it, so without this the callee's release takes
            // a count nobody transferred and the referenced storage dies early. Only on the arms
            // that reach Swift's own symbol; a Swift-source wrapper frame borrows and mints its own.
            //
            // An Optional already routed under Swift's @in convention is the exception: the callee
            // destroys the buffer's contents itself and the cleanup after the call frees the storage
            // raw, so the transient's own count is what crosses over. Minting a second one there
            // leaves it outstanding for good.
            if (ConsumedByDirectCallee(argumentDecl) && !_inConventionOptionalNames.Contains(csName))
            {
                if (plan.OwnedValueArgument is { } valueArgument)
                {
                    // A ~Copyable payload takes NEITHER arm: the lease's InitializeWithCopy traps,
                    // and the sibling hand-over is an ObjC refcount bump that does not describe this
                    // value either. Its ownership is already carried by the pin/MarkConsumed
                    // preflight paired with the wrapper's `.move()`.
                    if (TransfersConsumedArgumentByValueWitness(argumentDecl))
                        EmitOwnedValueArgumentTransfer(csWriter, csName,
                            valueArgument.CarrierTypeName, valueArgument.PayloadExpression);
                }
                else if (plan.OwnedHandOverHandle is { } handOver)
                {
                    EmitObjectArgumentTransfer(csWriter, csName, handOver);
                }
            }

            // Foundation.Data ABI decomposition for @_cdecl constructor/method wrappers:
            // Extract two nint words from the 16-byte Swift.Foundation.Data struct (mirrors the
            // SwiftString two-word path above). The DataProjection setup already declared the mutable
            // local {csName}Swift, so we ref it directly — no extra Buffer copy is needed. The local
            // names ({csName}_w0, {csName}_w1) match the P/Invoke parameter names emitted by
            // PInvokeEmitter, so GetCallArgumentString returns them via the default parameter.Name case.
            if (MarshallingHelpers.ShouldDecomposeDataForCdecl(_env.MethodDecl, argumentDecl.SwiftTypeSpec))
            {
                csWriter.WriteLine($"nint {csName}_w0 = Unsafe.As<Swift.Foundation.Data, nint>(ref {csName}Swift);");
                csWriter.WriteLine($"nint {csName}_w1 = Unsafe.Add(ref Unsafe.As<Swift.Foundation.Data, nint>(ref {csName}Swift), 1);");
            }

            return true;
        }

        /// <summary>
        /// How a simple enum taken <c>inout</c> by a <c>@_cdecl</c> wrapper crosses: the wrapper takes
        /// the address of the enum's Swift value, so the C# side hands over an address, never the
        /// constant. Null for any other argument.
        /// <list type="bullet">
        /// <item><description><see cref="CdeclInoutSimpleEnum.CallerValue"/>: an enum stored as its raw
        /// value (an <c>@objc</c> or imported one), whose C# value has Swift's bits at the same width:
        /// the reference to the caller's own value is the address.</description></item>
        /// <item><description><see cref="CdeclInoutSimpleEnum.Buffer"/>: any other enum, whose Swift
        /// value is its case (the C# constant names the case, it is not the bytes): a buffer of the
        /// enum's Swift size, written and read back through the enum's case codec.</description></item>
        /// </list>
        /// The P/Invoke signature, the body and its unsafe context all key off this one predicate.
        /// </summary>
        internal static CdeclInoutSimpleEnum? ClassifyCdeclInoutSimpleEnum(
            ArgumentDecl argument, MethodEnvironment env, out TypeRecord? record)
        {
            record = null;
            if (!argument.IsInOut || !env.MethodDecl.UsesCdeclWrapper || env.MethodDecl.IsAsync
                || !env.TypeDatabase.TryGetTypeRecord(argument.SwiftTypeSpec, out var candidate)
                || candidate.Kind != TypeRecordKind.Enum
                || !candidate.Flags.HasFlag(TypeRecordFlags.SimpleEnum))
                return null;
            record = candidate;
            return candidate.Flags.HasFlag(TypeRecordFlags.OptionSet) || SimpleEnumCrossing.CrossesAsRawValue(candidate)
                ? CdeclInoutSimpleEnum.CallerValue
                : CdeclInoutSimpleEnum.Buffer;
        }

        /// <summary>
        /// The body half of <see cref="ClassifyCdeclInoutSimpleEnum"/>. The value going in passes
        /// the enum's case floor first, exactly as a by-value argument does, so a case newer than the
        /// running OS is refused in managed code rather than handed to Swift; the value Swift writes
        /// back is Swift's own and is read as it is.
        /// </summary>
        private void EmitCdeclInoutSimpleEnum(CSharpWriter csWriter, ArgumentDecl argument, TypeRecord record, CdeclInoutSimpleEnum carrier)
        {
            var csName = NameProvider.GetMarshallingBaseName(argument);
            var csTypeName = record.CSharpTypeName.FullyQualifiedName;
            if (record.CaseFloorGuard != null)
                csWriter.WriteLine($"{SimpleEnumCaseFloors.RequireAvailable(record, csName)};");
            if (carrier == CdeclInoutSimpleEnum.CallerValue)
                return;

            // One stack byte at least: a one-case enum has no size and writes nothing, but the
            // wrapper still needs an address to bind.
            csWriter.WriteLines($$"""
                var {{csName}}Metadata = TypeMetadata.GetTypeMetadataOrThrow<{{csTypeName}}>();
                byte* {{csName}}Buffer = stackalloc byte[global::System.Math.Max((int){{csName}}Metadata.Size, 1)];
                if ({{csName}}Metadata.Size != 0)
                {
                    var {{csName}}Span = new Span<byte>({{csName}}Buffer, (int){{csName}}Metadata.Size);
                    SwiftMarshal.MarshalToSwift({{csName}}, ref {{csName}}Span);
                }
                IntPtr {{csName}}Ptr = (IntPtr){{csName}}Buffer;
                """);
            _cdeclFrozenStructInoutWritebacks.Add(
                $"{csName} = SwiftMarshal.MarshalMovedValueFromSlot<{csTypeName}>({csName}Buffer, {csName}Metadata);");
        }

        /// <summary>
        /// The case floor of a simple enum a direct Swift-convention import passes by address or by
        /// reference (<see cref="DirectSwiftCallLowering.ClassifySimpleEnum"/>): a non-frozen enum by
        /// value, and any enum taken <c>inout</c>. Those carriers hand Swift the C# value without a
        /// <see cref="MarshalledType.SimpleEnum"/> parameter, whose call-site guard covers the tag and
        /// raw-value carriers, so a case newer than the running OS is refused here instead, exactly as
        /// the <c>@_cdecl</c> wrapper's carriers refuse it (<see cref="EmitCdeclInoutSimpleEnum"/>).
        /// </summary>
        private void EmitDirectSimpleEnumCaseFloor(CSharpWriter csWriter, ArgumentDecl argument)
        {
            if (DirectSimpleEnumCaseFloorStatement(argument, _env) is { } statement)
                csWriter.WriteLine(statement);
        }

        /// <summary>
        /// The statement <see cref="EmitDirectSimpleEnumCaseFloor"/> writes, or null when the argument
        /// needs none: for a body that stages a direct call's arguments itself (an operator's).
        /// </summary>
        internal static string? DirectSimpleEnumCaseFloorStatement(ArgumentDecl argument, MethodEnvironment env)
        {
            if (!DirectSwiftCallLowering.IsDirectSwiftCall(env)
                || !env.TypeDatabase.TryGetTypeRecord(argument.SwiftTypeSpec, out var record)
                || !DirectSwiftCallLowering.IsSimpleEnum(record)
                || record.CaseFloorGuard == null)
                return null;
            var carrier = DirectSwiftCallLowering.ClassifySimpleEnum(record, argument.IsInOut);
            return carrier == DirectSimpleEnumCarrier.ByAddress
                || (argument.IsInOut && carrier == DirectSimpleEnumCarrier.UnderlyingValue)
                ? $"{SimpleEnumCaseFloors.RequireAvailable(record, NameProvider.GetMarshallingBaseName(argument))};"
                : null;
        }

        /// <summary>
        /// Emits marshalling code for frozen struct parameters passed by address
        /// (<see cref="WrapperValidation.PassesFrozenStructByAddress"/>: @_cdecl wrappers, and
        /// native thunks for structs swiftcc passes indirectly).
        /// Blittable frozen structs use stackalloc + MarshalToSwift to create a native buffer.
        /// Frozen structs with ref fields (e.g., containing String) use Payload.DangerousGetHandle()
        /// to get a pointer to the existing native buffer.
        /// Both paths produce an IntPtr variable ({name}Ptr) consumed by GetCallArgumentString.
        /// </summary>
        private void EmitCdeclFrozenStructMarshalling(CSharpWriter csWriter)
        {
            foreach (var argument in _env.MethodDecl.CSSignature.Skip(1))
            {
                if (ClassifyCdeclInoutSimpleEnum(argument, _env, out var enumRecord) is { } enumCarrier)
                {
                    EmitCdeclInoutSimpleEnum(csWriter, argument, enumRecord!, enumCarrier);
                    continue;
                }
                EmitDirectSimpleEnumCaseFloor(csWriter, argument);
                if (!WrapperValidation.PassesFrozenStructByAddress(argument, _env))
                    continue;

                // Skip parameters already handled by other marshalling paths:
                // - Bound generics (Array, Dict, Set, Optional) → EmitBoundGenericArguments
                // - Closures → EmitClosureMarshalling
                // - Type conversions (String, URL, Data) → EmitTypeConversions
                // - Native-remapped types → handled by NativeRemappedFrozen in PInvokeEmitter
                //
                // SIMD bound-generic aliases (Swift.SIMD2/3/4<Float>) are the exception:
                // PInvokeEmitter wires them through CdeclFrozenStruct so the param is IntPtr,
                // which means the wrapper body MUST emit the matching stackalloc/MarshalToSwift
                // setup here. Skipping them like other bound-generics would leave the wrapper
                // passing the raw Vector3/Vector4 value at a parameter slot now typed as IntPtr,
                // producing a CS-side type mismatch.
                if (_env.BoundGenericsHandler.IsBoundGeneric(argument) &&
                    !(argument.SwiftTypeSpec is NamedTypeSpec simdBgWrap && CdeclParamMapper.IsSimdVectorType(simdBgWrap)))
                    continue;
                if (_env.ClosureHandler.IsClosure(argument))
                    continue;
                if (MarshallingHelpers.IsConvertibleType(argument.SwiftTypeSpec))
                    continue;
                if (_env.TypeConversionHandler.HasNativeTypeRemapping(argument.SwiftTypeSpec))
                    continue;

                var csName = NameProvider.GetMarshallingBaseName(argument);
                var typeRecord = _env.TypeDatabase.GetTypeRecordOrAnyType(argument.SwiftTypeSpec);
                var csTypeName = typeRecord.CSharpTypeName.FullyQualifiedName;

                if (MarshallingHelpers.RequiresMemoryManagement(typeRecord))
                {
                    // A consumed argument passed by address owns the memory it is handed, so it
                    // gets the copy its hand-over lease holds; the caller's buffer stays its own.
                    if (_valueHandOverLeases.TryGetValue(csName, out var handOverLease))
                        csWriter.WriteLine($"IntPtr {csName}Ptr = {handOverLease}.Pointer;");
                    // Frozen struct with ref fields (e.g., has String): the native buffer
                    // is already allocated by the C# class's Payload. Get its handle.
                    else
                        csWriter.WriteLine($"IntPtr {csName}Ptr = {csName}.Payload.DangerousGetHandle();");
                }
                else if (_env.MethodDecl.IsAsync)
                {
                    // Async method: skip — frozen blittable struct params are heap-allocated
                    // by EmitAsync instead of stackalloc. stackalloc is unsafe across await
                    // boundaries because the stack buffer is invalidated when the frame suspends.
                    continue;
                }
                else
                {
                    // Sync method: blittable frozen struct — allocate a stack buffer, marshal the struct into it.
                    csWriter.WriteLines($"""
                        var {csName}Metadata = TypeMetadata.GetTypeMetadataOrThrow<{csTypeName}>();
                        byte* {csName}Buffer = stackalloc byte[(int){csName}Metadata.Size];
                        var {csName}Span = new Span<byte>({csName}Buffer, (int){csName}Metadata.Size);
                        SwiftMarshal.MarshalToSwift({csName}, ref {csName}Span);
                        IntPtr {csName}Ptr = (IntPtr){csName}Buffer;
                        """);

                    // inout: the Swift @_cdecl wrapper writes the mutated value back through the buffer
                    // pointer (var + defer { pointee = … }). Read it back into the now-`ref` public param
                    // after the call so the caller observes the mutation. The signature handler emits `ref`
                    // for every concrete inout; this is the readback half for blittable frozen structs.
                    // Primitives need no readback (their P/Invoke takes `ref value` directly); frozen
                    // structs with ref fields share the caller's Payload buffer in place (handled above).
                    // A simple enum is moved out of its buffer instead: the callee may store a case
                    // this binding does not name, which can hold a reference the stack buffer would
                    // otherwise drop.
                    if (argument.IsInOut && DirectSwiftCallLowering.IsSimpleEnum(typeRecord))
                        _cdeclFrozenStructInoutWritebacks.Add(
                            $"{csName} = SwiftMarshal.MarshalMovedValueFromSlot<{csTypeName}>({csName}Buffer, {csName}Metadata);");
                    else if (argument.IsInOut)
                        _cdeclFrozenStructInoutWritebacks.Add(
                            $"{csName} = SwiftMarshal.MarshalFromSwift<{csTypeName}>({csName}Ptr);");
                }
            }
        }

        /// <summary>
        /// Emits P/Invoke declarations for error helpers (SBW_GetErrorDescription, SBW_ReleaseError,
        /// SBW_Free, and optionally SBW_ExtractTypedError_*).
        /// Delegates to <see cref="ErrorDescriptionEmitter"/> for centralized emission.
        /// </summary>
        private void EmitErrorHelperPInvokes(CSharpWriter csWriter)
        {
            if (_syncPlan.SwiftError == null) return;

            var moduleDecl = _env.MethodDecl.ModuleDecl ?? throw new ArgumentNullException(nameof(_env.MethodDecl.ModuleDecl));
            var typeKey = (_env.ParentDecl as TypeDecl)?.SwiftTypeName.ModuleQualifiedName ?? moduleDecl.Name;
            var moduleLibPath = _env.TypeDatabase.GetLibraryPath(moduleDecl.Name);
            var wrapperLibPath = _env.TypeDatabase.AsyncLibraryName ?? moduleLibPath;

            // C1: Base error P/Invokes (GetErrorDescription, ReleaseError, Free)
            ErrorDescriptionEmitter.EmitCSharpBaseErrorPInvokesIfNeeded(
                csWriter, typeKey, moduleDecl.Name, wrapperLibPath,
                _env.PInvokeHelperContext, _emissionContext);

            // C2: Typed-throws extractor P/Invoke
            if (_syncPlan.SwiftError is { IsTypedThrows: true, SwiftErrorTypeName: not null, TypedErrorSafeSuffix: not null })
            {
                ErrorDescriptionEmitter.EmitCSharpTypedErrorExtractorIfNeeded(
                    csWriter, typeKey, moduleDecl.Name, wrapperLibPath,
                    _syncPlan.SwiftError.SwiftErrorTypeName, _syncPlan.SwiftError.TypedErrorSafeSuffix,
                    _env.PInvokeHelperContext, _emissionContext);
            }
        }

        /// <summary>
        /// Records the per-member CONSUME degrade for any suppressed EveryProtocol proxy referenced by a
        /// closure's <paramref name="consumeTypes"/> — the delegate RETURN of a closure PARAMETER, or the
        /// invoker ARGUMENTS of a returned closure — each marshalled C#→Swift. When the proxy was
        /// suppressed the closure callback / invoke-thunk drops its <c>static __v =&gt; new {Proxy}(__v)</c>
        /// wrap fallback silently; re-query the suppression predicate at the TypeSpec level and record one
        /// classified KnownLimitation row per distinct suppressed proxy against the owning method. Keyed on
        /// the suppressed-proxy predicate (the walk), so a no-proxy / <c>object</c> / union closure
        /// contributes nothing. The walk builds NO projection — a fresh projection of a Foundation.Data or
        /// ObjC-prefixed consume type would record an Apple-supplement dependency / bridge and change
        /// emission — so it emits no C# and the callback bodies stay byte-identical.
        /// </summary>
        private void RecordClosureConsumeDegrade(IEnumerable<TypeSpec> consumeTypes)
        {
            foreach (var consumeType in consumeTypes)
            {
                if (consumeType == null)
                    continue;
                // _env.ExistentialHandler carries CurrentModuleName, so a cross-module suppressed proxy is
                // qualified and matched against the dependency's cross-module set (not the local one).
                foreach (var proxyName in SuppressedProxyTypeSpecWalk.CollectSuppressedProxyNames(
                    consumeType, _env.ExistentialHandler, _emissionContext))
                {
                    SuppressedProxyReporting.Record(_env.MethodDecl, SuppressedProxyReporting.Site.ConsumeDegraded, proxyName);
                    // Flag the owning method so EmitMethod injects the warning-level SB0008 marker.
                    _emissionContext?.RecordConsumeDegradedMember(_env.MethodDecl);
                }
            }
        }

        /// <summary>
        /// Emits callback functions and pointers for escaping closures.
        /// When HasClosureCdeclWrapper is set, non-async closure callbacks use CallConvCdecl
        /// instead of CallConvSwift to avoid Mono JIT assertion crashes.
        /// </summary>
        private void EmitClosureCallbacks(CSharpWriter csWriter)
        {
            // Determine if callbacks should use Cdecl calling convention.
            // Async+throwing closures always use their own Cdecl pattern regardless.
            var useCdecl = _env.MethodDecl.HasCdeclClosureMarshalling;
            var closureParamCount = _env.MethodDecl.CSSignature.Skip(1).Count(_env.ClosureHandler.IsClosure);

            foreach (var argumentDecl in _env.MethodDecl.CSSignature.Skip(1).Where(_env.ClosureHandler.IsClosure))
            {
                var closureTypeSpec = _env.ClosureHandler.GetClosureTypeSpec(argumentDecl)!;
                if (!_env.ClosureHandler.IsSupportedClosure(closureTypeSpec))
                    continue;

                // A closure PARAMETER whose delegate RETURN references a suppressed EveryProtocol proxy
                // drops its C#→Swift wrap fallback in the callback's return marshalling
                // (BuildCallbackReturnStatement) — a silent CONSUME degrade of THIS member. The callback's
                // ARGUMENT trampoline is the opposite (Swift→C#) PRODUCE direction and is NOT recorded here.
                RecordClosureConsumeDegrade(new[] { closureTypeSpec.ReturnType });

                // @convention(c) closures, bare or Optional: emit [UnmanagedCallersOnly(CallConvCdecl)]
                // callback + [ThreadStatic] delegate storage. This is the AOT-safe path (no JIT
                // trampoline) the iOS simulator requires, in place of Marshal.GetFunctionPointerForDelegate.
                // The single slot is kept reentrancy-safe and leak-free by the save/restore stack
                // discipline (EmitConventionCSlotSaveDeclarations + the finally restore).
                if (UsesConventionCThreadStaticSlot(closureTypeSpec, closureParamCount))
                {
                    EmitConventionCCallback(csWriter, argumentDecl, closureTypeSpec);
                    csWriter.WriteLine();
                    continue;
                }

                if (_env.ClosureHandler.RequiresThunk(closureTypeSpec, _env.EmissionSymbol, closureParamCount))
                {
                    // Box-vs-raw context gate, shared by all three escaping-callback shapes
                    // below (non-throwing, throwing, indirect-return). On the non-cdecl legacy
                    // SwiftClosureData path the setter boxes the GCHandle in an `_SBClosureCtx`
                    // (legacyEscaping in EmitClosureMarshalling) and the context slot carries the
                    // box pointer with no Swift-side unbox, so the trampoline must read it via
                    // GetDelegateFromBoxedContext. A mismatch (box stored, raw read) misreads the
                    // box pointer as a GCHandle → InvalidCastException escaping the
                    // [UnmanagedCallersOnly] callback → SIGABRT. Computed ONCE here so the three
                    // callback shapes cannot drift out of sync — that drift was the original
                    // defect (throwing + indirect-return read raw while the setter boxed).
                    bool useBoxedContext = !useCdecl
                        && WrapperValidation.IsEffectivelyEscaping(
                            closureTypeSpec, argumentDecl.SwiftTypeSpec, _env.ClosureHandler, _env.MethodDecl);

                    // Baseline async closures (throwing or non-throwing) emit the
                    // Start-thunk callback pair. Non-baseline async closures no longer
                    // reach this emitter at all: ClosureHandler.IsSupportedClosure now
                    // rejects every non-baseline async shape (there is no emission path
                    // that both compiles and awaits the returned Task — the legacy
                    // SwiftClosureData callback is synchronous-only), so the enclosing
                    // member is skipped/tombstoned upstream in MemberEmissionValidator
                    // (SkipReason.UnsupportedClosure). The inner IsBaselineAsyncClosure
                    // guard below is therefore defensive — only baseline shapes arrive here.
                    if (_env.ClosureHandler.IsAsyncThrowingClosure(closureTypeSpec)
                        || _env.ClosureHandler.IsBaselineAsyncNonThrowingClosure(closureTypeSpec))
                    {
                        if (_env.ClosureHandler.IsBaselineAsyncClosure(closureTypeSpec))
                        {
                            ClosureEmitter.EmitAsyncThrowingClosureCallbackPointer(csWriter, _env.MethodDecl.Name, argumentDecl.Name, closureTypeSpec, _env.ClosureHandler, _env.EmissionSymbol);
                            ClosureEmitter.EmitAsyncThrowingClosureCallback(csWriter, _env.MethodDecl.Name, argumentDecl.Name, closureTypeSpec, _env.ClosureHandler, _env.EmissionSymbol);
                        }
                    }
                    // Check if this is a throwing closure (but not async+throwing)
                    else if (_env.ClosureHandler.IsThrowingClosure(closureTypeSpec))
                    {
                        // Throwing closures need a special callback that handles SwiftError. A
                        // non-cooperative managed exception is converted to a Swift error via
                        // SBW_CreateError_{module}; emit its C# P/Invoke here (the Swift @_cdecl
                        // helper is emitted alongside the closure adapter in the wrapper lib).
                        var moduleName = _env.MethodDecl.ModuleDecl?.Name ?? "SwiftBindings";
                        var errorMintLib = _env.TypeDatabase.AsyncLibraryName
                            ?? _env.TypeDatabase.GetLibraryPath(moduleName);
                        SwiftErrorMintEmitter.EmitPInvokeIfNeeded(csWriter, moduleName, errorMintLib, _env, _emissionContext);
                        RecordSwiftCallbackImport(csWriter, argumentDecl, useCdecl);
                        ClosureEmitter.EmitThrowingClosureCallbackPointer(csWriter, _env.MethodDecl.Name, argumentDecl.Name, closureTypeSpec, _env.ClosureHandler, _env.EmissionSymbol, useCdecl);
                        ClosureEmitter.EmitThrowingClosureCallback(csWriter, _env.MethodDecl.Name, argumentDecl.Name, closureTypeSpec, _env.ClosureHandler, _env.EmissionSymbol, moduleName, useCdecl, useBoxedContext);
                    }
                    // Check if this closure needs indirect return marshalling
                    else if (ClosureEmitter.UsesIndirectReturnCallback(closureTypeSpec, _env.ClosureHandler, useCdecl))
                    {
                        // A non-cdecl escaping closure with an address-only return reaches this branch
                        // with a boxed context (see shared gate above); Swift passes the result buffer
                        // in its indirect-result register.
                        RecordSwiftCallbackImport(csWriter, argumentDecl, useCdecl);
                        ClosureEmitter.EmitIndirectReturnCallbackPointer(csWriter, _env.MethodDecl.Name, argumentDecl.Name, closureTypeSpec, _env.ClosureHandler, _env.EmissionSymbol, useCdecl);
                        ClosureEmitter.EmitIndirectReturnCallback(csWriter, _env.MethodDecl.Name, argumentDecl.Name, closureTypeSpec, _env.ClosureHandler, _env.EmissionSymbol, useCdecl, useBoxedContext);
                    }
                    else
                    {
                        // Legacy SwiftClosureData escaping path: SwiftClosureData.context stores
                        // an `_SBClosureCtx` box pointer (when the runtime dylib is packaged)
                        // so Swift's release of the closure deinits the box and frees the
                        // wrapped GCHandle. The trampoline must unbox to recover the GCHandle
                        // (useBoxedContext from the shared gate above).
                        RecordSwiftCallbackImport(csWriter, argumentDecl, useCdecl);
                        ClosureEmitter.EmitClosureCallbackPointer(csWriter, _env.MethodDecl.Name, argumentDecl.Name, closureTypeSpec, _env.ClosureHandler, _env.EmissionSymbol, useCdecl);
                        ClosureEmitter.EmitEscapingClosureCallback(csWriter, _env.MethodDecl.Name, argumentDecl.Name, closureTypeSpec, _env.ClosureHandler, _env.EmissionSymbol, useCdecl, useBoxedContext);
                    }
                    csWriter.WriteLine();
                }
            }
        }

        /// <summary>
        /// Records that this member's import hands the closure of <paramref name="argumentDecl"/> to Swift
        /// as a Swift-convention callback, so a contradicted plan on the callback withdraws this member
        /// (<see cref="SwiftPlanContradictions"/>). Recorded where the callback's own record goes
        /// (<c>ClosureEmitter.RecordSwiftCallback</c>); a C-convention callback is not a Swift transition.
        /// </summary>
        private void RecordSwiftCallbackImport(CSharpWriter csWriter, ArgumentDecl argumentDecl, bool useCdecl)
        {
            if (useCdecl || _env.ClosureHandler.EmissionContext is not { } emissionContext)
                return;
            emissionContext.RecordCallbackImport(
                ClosureHandler.GetCallbackFunctionName(_env.MethodDecl.Name, argumentDecl.Name, _env.EmissionSymbol),
                CurrentImportKey(csWriter));
        }

        /// <summary>
        /// Emits a static helper method for the @_cdecl invoke thunk of a closure return type.
        /// The helper wraps the delegate* unmanaged[Cdecl] call in a regular static method so that
        /// the lambda body only makes a managed call (Mono JIT crashes with !ji->async assertion
        /// when native indirect calls are made directly from lambda/delegate bodies).
        /// </summary>
        private void EmitClosureReturnInvokeThunkHelper(CSharpWriter csWriter)
        {
            if (!_env.MethodDecl.UsesCdeclWrapper) return;

            // Check if method returns a closure (or optional closure)
            var returnArg = _env.MethodDecl.CSSignature.First();
            ClosureTypeSpec? closureTypeSpec = null;

            if (_env.ClosureHandler.IsClosure(returnArg))
                closureTypeSpec = _env.ClosureHandler.GetClosureTypeSpec(returnArg);
            else if (_env.ClosureHandler.IsOptionalClosure(returnArg.SwiftTypeSpec))
                closureTypeSpec = _env.ClosureHandler.GetClosureTypeSpec(returnArg);

            if (closureTypeSpec == null) return;
            if (!_env.ClosureHandler.IsSupportedClosure(closureTypeSpec)) return;
            if (!ClosureEmitter.CanUseInvokeThunk(closureTypeSpec, _env.ClosureHandler)) return;
            // An existential result whose proxy was suppressed cannot be adopted by the invoker.
            // This helper is written ahead of the member-body checkpoint, so it must not throw:
            // skip it, and let the body's own suppression check restub the member.
            if (_env.ClosureHandler.IsProxyReferenceSuppressed(closureTypeSpec.ReturnType)) return;

            var helperName = ClosureEmitter.GetInvokeThunkHelperName(_env.EmissionSymbol);
            var entryPoint = ClosureEmitter.GetInvokeThunkEntryPoint(_env.EmissionSymbol);
            var moduleDecl = _env.MethodDecl.ModuleDecl ?? throw new ArgumentNullException(nameof(_env.MethodDecl.ModuleDecl));
            var moduleLibPath = _env.TypeDatabase.GetLibraryPath(moduleDecl.Name);
            var libPath = _env.TypeDatabase.AsyncLibraryName ?? moduleLibPath;

            // A [DllImport] cannot sit inside a generic type (CS7042), and the invoker class that
            // calls it has to sit beside it. On a generic parent both go into the non-generic
            // {Parent}_PInvoke helper class instead — the hoist the closure-PARAMETER bridges
            // already perform for their callbacks and P/Invokes. Neither declaration mentions the
            // parent's type parameters (the thunk takes the closure as two nints, and a closure
            // whose own signature names an unresolved generic is refused by CanUseInvokeThunk), so
            // the move costs nothing. References read ClosureReturnInvokerQualifier, which is
            // derived from the same PInvokeHelperContext this branch tests.
            if (_env.PInvokeHelperContext != null)
            {
                var helperWriter = new System.IO.StringWriter();
                var helperCsWriter = new CSharpWriter(helperWriter) { Indent = 0 };
                ClosureEmitter.EmitCSharpInvokeThunkHelper(helperCsWriter, closureTypeSpec, _env.ClosureHandler,
                    helperName, entryPoint, libPath, invokerIsExternallyVisible: true);
                helperCsWriter.Flush();
                _env.PInvokeHelperContext.RawCodeBlocks.Add(helperWriter.ToString());
                return;
            }

            ClosureEmitter.EmitCSharpInvokeThunkHelper(csWriter, closureTypeSpec, _env.ClosureHandler,
                helperName, entryPoint, libPath);
        }

        /// <summary>
        /// Gets the convention-c callback field name for a parameter of the member being emitted. The
        /// slot and thunk are members of the enclosing type, so the name carries a digest of the
        /// member's Swift symbol: overloads that share a name and a callback label each keep their own.
        /// </summary>
        private string GetConventionCCallbackName(string paramName) =>
            $"_convC_{_env.MethodDecl.Name}_{EmitterUtility.DeterministicHash8(_env.MethodDecl.MangledName)}_{NameProvider.StripVerbatimPrefix(paramName)}";

        /// <summary>
        /// True for a <c>@convention(c)</c> closure parameter — bare or <c>Optional</c> — which marshals
        /// through the per-method+param <c>[ThreadStatic]</c> delegate slot (<c>{base}_del</c>) +
        /// <c>[UnmanagedCallersOnly]</c> thunk rather than <c>Marshal.GetFunctionPointerForDelegate</c>.
        /// That is the AOT-safe path (no JIT trampoline) the iOS simulator requires, and
        /// <c>GetFunctionPointerForDelegate</c> rejects the generic delegate types the surface
        /// declares in any case. The slot sites that MUST gate on this same predicate, or they drift
        /// out of sync (a slot written but never declared/restored, or a save with no matching set):
        /// set (<see cref="EmitClosureMarshalling"/>), thunk/field (<see cref="EmitConventionCCallback"/>),
        /// save (<see cref="EmitConventionCSlotSaveDeclarations"/>) and restore (the finally cleanup),
        /// on every path that writes the slot — methods and constructors alike.
        /// </summary>
        private bool UsesConventionCThreadStaticSlot(ClosureTypeSpec closureTypeSpec, int closureParamCount) =>
            _env.ClosureHandler.IsConventionC(closureTypeSpec, _env.EmissionSymbol, closureParamCount);

        /// <summary>
        /// Emits the pre-try save local <c>var {base}_delSaved = {base}_del;</c> for each
        /// <c>@convention(c)</c> closure parameter. Declared BEFORE the try block (like the existential
        /// heap declarations) so it remains in scope in the trailing finally, where the slot is restored.
        /// Capturing the slot's prior occupant and restoring it — rather than clearing to null — keeps the
        /// single <c>[ThreadStatic]</c> slot reentrancy-safe: a callback that synchronously re-enters the
        /// same method+param saves the outer delegate, installs its own, then restores the outer on the way
        /// out, so the outer call's later invocations still observe the correct delegate. Restoring (vs.
        /// leaving the slot written) also releases the captured reference, closing the leak.
        /// </summary>
        private void EmitConventionCSlotSaveDeclarations(CSharpWriter csWriter, bool needsTryFinally)
        {
            // The save local is read only by the finally restore. With no finally there is nothing to
            // restore into, so emitting the local would leave it unused (and the slot un-restored
            // anyway). A non-optional @convention(c) closure forces needsTryFinally everywhere it can
            // be restored; the lone exception is an async instance method (cleanup deferred to the async
            // callback, no finally), which keeps its pre-existing un-restored slot behaviour.
            if (!needsTryFinally)
                return;

            var closureParamCount = _env.MethodDecl.CSSignature.Skip(1).Count(_env.ClosureHandler.IsClosure);
            foreach (var argumentDecl in _env.MethodDecl.CSSignature.Skip(1).Where(_env.ClosureHandler.IsClosure))
            {
                var closureTypeSpec = _env.ClosureHandler.GetClosureTypeSpec(argumentDecl)!;
                if (!_env.ClosureHandler.IsSupportedClosure(closureTypeSpec))
                    continue;
                if (!UsesConventionCThreadStaticSlot(closureTypeSpec, closureParamCount))
                    continue;

                var csName = NameProvider.GetMarshallingBaseName(argumentDecl);
                var baseName = GetConventionCCallbackName(csName);
                csWriter.WriteLine($"var {baseName}_delSaved = {baseName}_del;");
            }
        }

        /// <summary>
        /// Emits a [ThreadStatic] delegate field, [UnmanagedCallersOnly(CallConvCdecl)] callback,
        /// and function pointer field for an @convention(c) closure parameter.
        /// This replaces Marshal.GetFunctionPointerForDelegate which requires JIT on iOS AOT/Mono.
        ///
        /// Thread safety + reentrancy: the slot is [ThreadStatic], so concurrent calls on different
        /// threads never share it. Within a thread the slot CAN be overwritten by a synchronous
        /// reentrant call (the invoked closure calls back into the same method+parameter before the
        /// outer call returns), so the slot is wrapped in a save/restore discipline at each call site:
        /// a local captures the prior occupant before the try, setup installs this call's delegate,
        /// and the finally restores the prior occupant (see EmitConventionCSlotSaveDeclarations and the
        /// restore in EmitSafeHandleRelease). A genuine call-after-return escape — Swift invoking the
        /// pointer after the method has returned — is not supportable through a thread-static slot and
        /// is left unsupported by design; the ABI demangler conservatively marks every @convention(c)
        /// closure escaping, so it cannot be distinguished from a synchronous one here.
        /// </summary>
        private void EmitConventionCCallback(CSharpWriter csWriter, ArgumentDecl argumentDecl, ClosureTypeSpec closureTypeSpec)
        {
            var csName = NameProvider.StripVerbatimPrefix(NameProvider.GetMarshallingBaseName(argumentDecl));
            var baseName = GetConventionCCallbackName(csName);
            var delegateType = _env.ClosureHandler.GetCSharpDelegateType(closureTypeSpec);

            // Build parameter list and return type using ClosureHandler's type translation
            var closureReturn = closureTypeSpec.ReturnType;
            bool returnsVoid = closureReturn.IsEmptyTuple;
            bool returnsBool = !returnsVoid && MarshallingHelpers.IsBoolType(closureReturn);

            var paramDecls = new List<string>();
            var paramCalls = new List<string>();
            int argIdx = 0;
            foreach (var elem in closureTypeSpec.EachArgument())
            {
                var pinvokeType = _env.ClosureHandler.TranslateTypeSpecToPInvokeType(elem);
                paramDecls.Add($"{pinvokeType} arg{argIdx}");
                // The callback parameter carries the P/Invoke type (byte for Bool, the underlying
                // integer for a simple enum) but the delegate declares the idiomatic C# type
                // (bool / the enum). Forwarding the raw arg produces CS1503. Convert here to match
                // GetCSharpDelegateType's idiomatic projection — same bridge GetInvokeArgExpression
                // performs for the escaping/cdecl callbacks.
                if (MarshallingHelpers.IsBoolType(elem))
                {
                    paramCalls.Add($"arg{argIdx} != 0");
                }
                else if (_env.ClosureHandler.IsSimpleEnum(elem))
                {
                    var enumType = _env.ClosureHandler.TranslateTypeSpecToCSharp(elem);
                    paramCalls.Add($"({enumType})arg{argIdx}");
                }
                else if (pinvokeType == "void*" && elem is NamedTypeSpec pointerSpec &&
                         TypeDatabaseExtensions.IsPointerType(pointerSpec))
                {
                    // A pointer arrives as void* but the delegate declares IntPtr: the same bridge
                    // the cdecl callbacks' GetInvokeArgExpression applies.
                    paramCalls.Add($"new global::System.IntPtr(arg{argIdx})");
                }
                else
                {
                    paramCalls.Add($"arg{argIdx}");
                }
                argIdx++;
            }

            var callbackReturnType = returnsVoid ? "void" : (returnsBool ? "byte" : _env.ClosureHandler.TranslateTypeSpecToPInvokeType(closureReturn));
            var callbackParams = string.Join(", ", paramDecls);
            var callArgs = string.Join(", ", paramCalls);

            // Build the Cdecl function pointer type (not Swift calling convention)
            var cdeclFuncPtrType = paramDecls.Count == 0
                ? $"delegate* unmanaged[Cdecl]<{callbackReturnType}>"
                : $"delegate* unmanaged[Cdecl]<{string.Join(", ", paramDecls.Select(p => p.Split(' ')[0]))}, {callbackReturnType}>";

            // Emit [ThreadStatic] delegate storage
            csWriter.WriteLine($"[ThreadStatic] private static {delegateType}? {baseName}_del;");
            csWriter.WriteLine();

            // Emit [UnmanagedCallersOnly] callback.
            // @convention(c) closures are non-throwing and have no error channel back to Swift,
            // and this callback is invoked synchronously from native Swift. A managed exception
            // unwinding out of the UnmanagedCallersOnly boundary into native frames aborts the
            // process (SIGABRT). Wrap the body so an unhandled exception becomes a controlled
            // FailFast instead. FailFast is [DoesNotReturn], but C#'s end-point-reachability
            // analysis (CS0161) does NOT honor [DoesNotReturn], so the catch needs a definite
            // terminator on value-returning callbacks; the trailing `throw;` provides one
            // (unreachable at runtime, type-agnostic for void and value-returning shapes).
            csWriter.WriteLine("[global::System.Runtime.InteropServices.UnmanagedCallersOnly(CallConvs = new[] { typeof(global::System.Runtime.CompilerServices.CallConvCdecl) })]");
            csWriter.WriteLine($"private static unsafe {callbackReturnType} {baseName}_impl({callbackParams})");
            csWriter.WriteLine("{");
            csWriter.Indent++;
            csWriter.WriteLine("try");
            csWriter.WriteLine("{");
            csWriter.Indent++;
            if (returnsVoid)
            {
                csWriter.WriteLine($"{baseName}_del!({callArgs});");
            }
            else if (returnsBool)
            {
                csWriter.WriteLine($"return (byte)({baseName}_del!({callArgs}) ? 1 : 0);");
            }
            else
            {
                csWriter.WriteLine($"return ({callbackReturnType}){baseName}_del!({callArgs});");
            }
            csWriter.Indent--;
            csWriter.WriteLine("}");
            csWriter.WriteLine("catch (global::System.Exception __ex)");
            csWriter.WriteLine("{");
            csWriter.Indent++;
            csWriter.WriteLine("SwiftClosureMarshaller.FailFastUnhandledClosureException(__ex);");
            csWriter.WriteLine("throw;");
            csWriter.Indent--;
            csWriter.WriteLine("}");
            csWriter.Indent--;
            csWriter.WriteLine("}");
            csWriter.WriteLine();

            // Emit function pointer field
            csWriter.WriteLine($"private static unsafe readonly {cdeclFuncPtrType} {baseName}_ptr = &{baseName}_impl;");
        }

        /// <summary>
        /// Emits the SafeHandle add reference.
        /// Frozen structs are passed as lowered buffers, so explicit retain is needed.
        /// Non-frozen structs are passed as SafeHandle, so reference counting is managed automatically.
        /// Generics are copied prior to the call via MarshalToSwift, no ref counting is needed on a copy. InitWithCopy is called to create a copy.
        /// </summary>
        private void EmitSafeHandleAddRef(CSharpWriter csWriter)
        {
            if (_env.MethodDecl.MethodType != MethodType.Static && !_env.MethodDecl.IsConstructor)
            {
                if (_env.ParentDecl is StructDecl structDecl)
                {
                    var typeRecord = _env.TypeDatabase.GetTypeRecordOrThrow(structDecl.SwiftTypeName);
                    if (MarshallingHelpers.RequiresMemoryManagement(typeRecord) || !MarshallingHelpers.IsTypeFrozen(typeRecord))
                    {
                        // Async struct instance methods: the DeferredSafeHandleRelease holder owns
                        // the +1 refcount end-to-end (its ctor calls DangerousAddRef and the cleanup
                        // loop calls DangerousRelease). EmitSafeHandleRelease returns early for
                        // async, so a separate pre-call AddRef would never be released — pinning
                        // the SafeHandle open forever. Skip it; the holder is the sole live +1.
                        if (!_env.MethodDecl.IsAsync)
                        {
                            csWriter.WriteLine($"var {SuccessName} = false;");
                            csWriter.WriteLine($"_payload.DangerousAddRef(ref {SuccessName});");
                        }
                    }
                }
                else if (_env.ParentDecl is ClassDecl classParent)
                {
                    if (!classParent.IsObjCRooted)
                    {
                        // For async class instance methods, skip DangerousAddRef — the async holder
                        // already contains (object)this (preventing GC) and RetainedSelfPtr with
                        // Arc.Retain (keeping the Swift object alive). EmitSafeHandleRelease returns
                        // early for async methods, so this AddRef would leak permanently.
                        if (!_env.MethodDecl.IsAsync)
                        {
                            // Swift classes use SwiftClassHandle — still need DangerousAddRef/Release
                            // to prevent SafeHandle closure during P/Invoke
                            csWriter.WriteLine($"var {SuccessName} = false;");
                            csWriter.WriteLine($"_handle.DangerousAddRef(ref {SuccessName});");
                        }
                    }
                    // ObjC-rooted: no SafeHandle to lease. Self is read as the bare object pointer,
                    // which is the wrapper's last use, so under a precise collector its finalizer
                    // could release the object mid-call: hold it until the call returns, as a
                    // borrowed argument is held. (Async: the holder carries `this`.)
                    else if (!_env.MethodDecl.IsAsync)
                    {
                        _borrowedObjectArgumentNames.Add("this");
                    }
                }
                else if (_env.ParentDecl is EnumDecl)
                {
                    // Non-simple enums use _payload SafeHandle like classes.
                    // Same async constraint as struct: DeferredSafeHandleRelease owns the +1
                    // end-to-end on async paths; a pre-call AddRef would leak.
                    if (!_env.MethodDecl.IsAsync)
                    {
                        csWriter.WriteLine($"var {SuccessName} = false;");
                        csWriter.WriteLine($"_payload.DangerousAddRef(ref {SuccessName});");
                    }
                }
            }

            foreach (var argumentDecl in _env.MethodDecl.CSSignature.Skip(1).Where(a => !a.IsGeneric && !_env.BoundGenericsHandler.IsBoundGeneric(a) && !_env.ClosureHandler.IsClosure(a) && !_env.TupleHandler.IsTuple(a) && !_env.ExistentialHandler.IsExistential(a) && (_env.MethodDecl.IsAccessor || !MarshallingHelpers.IsConvertibleType(a.SwiftTypeSpec))))
            {
                // @_cdecl property wrapper: String params are passed as (IntPtr, int) directly.
                // Skip PayloadBuffer extraction — there's no SwiftString to extract from. A carved-out
                // scalar LocalizedStringResource setter is passed the same (Utf8Ptr, Utf8Len) pair,
                // so it skips the buffer/Handle extraction identically.
                if (_env.MethodDecl.UsesCdeclPropertyWrapper &&
                    argumentDecl.SwiftTypeSpec is NamedTypeSpec strArgNts &&
                    (strArgNts.Name == "Swift.String" || MarshallingHelpers.IsLocalizedStringResource(strArgNts)))
                    continue;

                TypeRecord typeRecord = _env.TypeDatabase.GetTypeRecordOrThrow(argumentDecl.SwiftTypeSpec);
                var csName = NameProvider.GetMarshallingBaseName(argumentDecl);

                // ObjC bridged/rooted types: extract Handle from .NET iOS binding object.
                // ObjC-rooted classes (same-module Swift classes inheriting NSObject) use .Handle
                // instead of .Payload, just like Apple framework ObjC-bridged types.
                // ObjC-bridgeable value types (URL) use the same pattern for accessors only —
                // non-accessor methods are handled by EmitTypeConversions via projection plan.
                if (MarshallingHelpers.IsObjCBridged(typeRecord) ||
                    MarshallingHelpers.IsObjCRooted(typeRecord) ||
                    (_env.MethodDecl.IsAccessor && MarshallingHelpers.IsObjCBridgeable(typeRecord)))
                {
                    // An Apple NS_STRING_ENUM projects to a C# enum, which has no Handle (and, being
                    // a value type, no null to coalesce): convert through the platform binding's
                    // constant group first, holding the constant in a local so the managed wrapper
                    // around the global NSString stays rooted while the call runs.
                    var typedEnumCarrier = typeRecord.Flags.HasFlag(TypeRecordFlags.AppleTypedEnum)
                        ? typeRecord.NativeTypeName?.FullyQualifiedName
                        : null;
                    // Both arms below read a handle off an object the managed side keeps owning, so
                    // against a callee that consumes its argument the pointer would arrive at +0 and
                    // the callee's release would take a count nobody transferred — the same
                    // under-retain the frozen-struct arm below hands over with a value-witness copy.
                    // Retained isa-dispatched (an NSObject-rooted payload needs objc_retain, not
                    // swift_retain) and null-tolerant, so the nil arm stays IntPtr.Zero.
                    bool handsOverObjCHandle = ConsumedByDirectCallee(argumentDecl);

                    if (typedEnumCarrier is not null)
                    {
                        var typedEnum = new AppleTypedEnumAdapter(typeRecord.CSharpTypeName.FullyQualifiedName, typedEnumCarrier);
                        csWriter.WriteLine($"var {csName}Constant = {typedEnum.ToCarrier(csName)};");
                        EmitObjCArgumentHandleLocal(csWriter, $"{csName}Handle", $"{csName}Constant.Handle", csName,
                            owner: $"{csName}Constant", handsOverObjCHandle);
                        continue;
                    }

                    // Null is nil only for an Optional parameter; a disposed wrapper is refused either way.
                    var liveHandle = WrapperValidation.IsOptionalType(argumentDecl.SwiftTypeSpec)
                        ? LiveHandleExpressions.ObjCOptionalArgument(csName)
                        : LiveHandleExpressions.ObjCArgument(csName, csName);
                    EmitObjCArgumentHandleLocal(csWriter, $"{csName}Handle", liveHandle, csName,
                        owner: csName, handsOverObjCHandle);
                    continue;
                }

                if (MarshallingHelpers.IsFrozenStructProjectedAsClass(typeRecord))
                {
                    csWriter.WriteLine($"using PayloadBuffer<{typeRecord.CSharpTypeName}.Buffer> {csName}Disposable = {csName}.PayloadBuffer;");
                    EmitOwnedArgumentRetain(csWriter, argumentDecl, typeRecord.CSharpTypeName.ToString(), $"{csName}.Payload");
                }
            }

            // @_cdecl tuple params: create a buffer with elements at ABI offsets.
            // ValueTuple has StructLayout.Auto which is incompatible with P/Invoke marshalling.
            // Allocate via tuple metadata, write elements at GetElementOffset positions, pass IntPtr.
            if (_env.MethodDecl.UsesCdeclWrapper)
            {
                foreach (var arg in _env.MethodDecl.CSSignature.Skip(1)
                    .Where(a => _env.TupleHandler.IsTuple(a)))
                {
                    var tupleTypeSpec = _env.TupleHandler.GetTupleTypeSpec(arg)!;
                    // Only emit buffer marshalling for tuples every element of which has a fixed-size,
                    // ABI-faithful slot representation: blittable primitives (written by value) and pure
                    // Swift class elements (written as their object handle). Other element kinds need
                    // per-element marshalling that doesn't exist yet — they fail closed at the validator.
                    if (!_env.TupleHandler.IsCdeclBufferMarshallableTuple(tupleTypeSpec))
                        continue;
                    var csName = NameProvider.GetMarshallingBaseName(arg);
                    var elements = tupleTypeSpec.Elements;

                    // Build metadata accessor calls for each element type. For a class element the
                    // translated C# type is its ISwiftObject wrapper, whose GetTypeMetadataOrThrow<T>()
                    // resolves the Swift class metadata — so the tuple metadata sizes that slot as a
                    // single pointer (8 bytes) and GetElementOffset(i) is the ABI-correct slot offset.
                    // A Swift.String element projects to C# `string` (no Swift metadata accessor), so it
                    // is sized via the SwiftString runtime metadata (a 16-byte / two-word value slot).
                    var metadataArgs = new List<string>();
                    for (int i = 0; i < elements.Count; i++)
                    {
                        if (MarshallingHelpers.IsSwiftString(elements[i]))
                        {
                            metadataArgs.Add("TypeMetadata.GetTypeMetadataOrThrow<global::Swift.SwiftString>()");
                            continue;
                        }
                        if (_env.TupleHandler.IsCompositionExistentialElement(elements[i]))
                        {
                            // Composition existential (any P & Q, EC2+): the tuple slot is an opaque
                            // existential container whose stride is determined by the non-marker protocol
                            // count (EC2 = 48 bytes / 6 words). GetExistentialTypeMetadata(count) sizes it.
                            var protocolCount = _env.TupleHandler.GetCompositionExistentialElementProtocolCount(elements[i]);
                            metadataArgs.Add($"TypeMetadata.GetExistentialTypeMetadata({protocolCount})");
                            continue;
                        }
                        var elemType = _env.TupleHandler.TranslateElementTypeToCSharp(elements[i]);
                        metadataArgs.Add($"TypeMetadata.GetTypeMetadataOrThrow<{elemType}>()");
                    }

                    csWriter.WriteLine($"var {csName}TupleMeta = TypeMetadata.GetTupleTypeMetadataFromElements(");
                    csWriter.WriteLine($"    {string.Join(", ", metadataArgs)});");
                    csWriter.WriteLine($"byte* {csName}Buf = stackalloc byte[(int){csName}TupleMeta.Size];");
                    for (int i = 0; i < elements.Count; i++)
                    {
                        var itemAccess = $"{csName}.Item{i + 1}";
                        var slotExpr = $"{csName}Buf + (int){csName}TupleMeta.AsTupleMetadata()->GetElementOffset({i})";
                        if (CdeclParamMapper.IsCdeclPrimitive(elements[i]))
                        {
                            // Primitive scalar: the C# value is byte-for-byte the slot, written by value.
                            csWriter.WriteLine($"global::System.Runtime.CompilerServices.Unsafe.Write({slotExpr}, {itemAccess});");
                        }
                        else if (MarshallingHelpers.IsSwiftString(elements[i]))
                        {
                            // Swift.String element: the tuple slot is a 16-byte (two-word) value, NOT a
                            // pointer. The element is already projected as a Swift.SwiftString that owns
                            // its 16-byte storage, so bit-copy that borrowed value (Read<Buffer> through
                            // the payload handle) straight into the slot — no fresh materialization, no
                            // UTF-8 round-trip. The copy is a +0 alias of the source element's storage:
                            // the owning ValueTuple is GC.KeepAlive'd past the call (the same source
                            // keep-alive the class slot relies on) so the SwiftString's SafeHandle cannot
                            // finalize and release the value mid-call, and the Swift wrapper's typed
                            // `.pointee` load retains it for the call's duration.
                            csWriter.WriteLine($"global::System.Runtime.CompilerServices.Unsafe.Write({slotExpr}, global::System.Runtime.CompilerServices.Unsafe.Read<global::Swift.SwiftString.Buffer>((void*){itemAccess}.Payload.DangerousGetHandle()));");
                        }
                        else if (_env.TupleHandler.IsCompositionExistentialElement(elements[i]))
                        {
                            // Composition existential element (any P & Q, EC2+): project the element to its
                            // ExistentialContainerN via ISwiftExistentialConvertible.GetExistentialContainer()
                            // — for a composition (≥2 protocols) this is ALWAYS a borrowed (+0) container
                            // (owns=false, keep-alive = the source). CopyTo bit-copies the container struct
                            // into the slot (`*(ECN*)slot = container`). The owning ValueTuple is
                            // GC.KeepAlive'd past the call (see EmitTupleParamKeepAlive) so the borrowed
                            // payload/witness-tables survive; the stackalloc buffer IS the transport, and
                            // because the container is +0 there is no per-element teardown to do.
                            var containerVar = $"{csName}Container{i}";
                            var conversion = _env.TupleHandler.GetCompositionExistentialElementConversion(elements[i], itemAccess);
                            csWriter.WriteLine($"var {containerVar} = {conversion};");
                            csWriter.WriteLine($"{containerVar}.CopyTo((IntPtr)({slotExpr}));");
                        }
                        else
                        {
                            // Class element: write the raw object handle (IntPtr) into the pointer-width
                            // slot. The handle is borrowed (+0) — the owning ValueTuple is GC.KeepAlive'd
                            // past the native call (see EmitTupleParamKeepAlive) so the SafeHandle backing
                            // it cannot be finalized and release the Swift object mid-call.
                            csWriter.WriteLine($"global::System.Runtime.CompilerServices.Unsafe.Write({slotExpr}, {itemAccess}.Payload.DangerousGetHandle());");
                        }
                    }
                    csWriter.WriteLine($"var {csName}Ptr = (IntPtr){csName}Buf;");
                }
            }

            // NOTE: For async methods, non-frozen parameter copy buffers are created in EmitAsync
            // (before the GCHandle holder) using InitializeWithCopy. The {param}Handle and
            // {param}CopyBuffer variables are already declared there. Nothing more to do here.
        }

        /// <summary>
        /// Emits the SafeHandle release.
        /// Frozen structs are passed as lowered buffers, so explicit release is needed.
        /// Non-frozen structs are passed as SafeHandle, so reference counting is managed automatically.
        /// Generics are copied prior to the call via MarshalToSwift, no ref counting is needed on a copy; Destroy is called on the copy.
        ///
        /// For async instance methods, DangerousRelease is deferred until the async callback fires.
        /// This prevents the SafeHandle from being released while the Swift async Task is still running.
        /// </summary>
        private void EmitSafeHandleRelease(CSharpWriter csWriter)
        {
            // For async instance methods, skip immediate release - the callback will handle it
            // via DeferredSafeHandleRelease stored in the async holder
            if (_env.MethodDecl.IsAsync && _env.MethodDecl.MethodType != MethodType.Static && !_env.MethodDecl.IsConstructor)
            {
                // Async instance methods defer release to callback
                return;
            }

            if (_env.MethodDecl.MethodType != MethodType.Static && !_env.MethodDecl.IsConstructor)
            {
                if (_env.ParentDecl is StructDecl structDecl)
                {
                    var typeRecord = _env.TypeDatabase.GetTypeRecordOrThrow(structDecl.SwiftTypeName);
                    if (MarshallingHelpers.RequiresMemoryManagement(typeRecord) || !MarshallingHelpers.IsTypeFrozen(typeRecord))
                    {
                        csWriter.WriteLine($"if ({SuccessName})");
                        csWriter.WriteLine($"   _payload.DangerousRelease();");
                    }
                }
                else if (_env.ParentDecl is ClassDecl classParentRel)
                {
                    if (!classParentRel.IsObjCRooted)
                    {
                        // Swift classes use SwiftClassHandle
                        csWriter.WriteLine($"if ({SuccessName})");
                        csWriter.WriteLine($"   _handle.DangerousRelease();");
                    }
                    // ObjC-rooted: no SafeHandle release — NSObject manages lifecycle
                }
                else if (_env.ParentDecl is EnumDecl)
                {
                    // Non-simple enums use _payload SafeHandle like classes
                    csWriter.WriteLine($"if ({SuccessName})");
                    csWriter.WriteLine($"   _payload.DangerousRelease();");
                }
            }

            foreach (var argumentDecl in _env.MethodDecl.CSSignature.Skip(1))
            {
                var csName = NameProvider.GetMarshallingBaseName(argumentDecl);

                if (argumentDecl.IsGeneric)
                {
                    // Two conditions have to hold before this buffer may be destroyed, and neither
                    // was asked before. First, the callee must not already own it: an argument the
                    // callee consumes is passed @in, so Swift destroys the buffer itself (for a
                    // ~Copyable value, that is its deinit) and a destroy here is the second one.
                    // Second, the buffer must be live — the pointer is published only once
                    // MarshalToSwift has filled the span, so a null pointer means setup threw
                    // before there was any value to destroy.
                    if (ConsumedByDirectCallee(argumentDecl))
                        continue;

                    var csTypeParamName = _env.GenericTypeMapping[argumentDecl.SwiftTypeSpec.ToString()].TypeParameter;
                    var metadataName = NameProvider.GetMetadataName(csTypeParamName);
                    var payloadName = NameProvider.GetPayloadName(csName);
                    csWriter.WriteLine($"if ({payloadName} != IntPtr.Zero)");
                    csWriter.WriteLine($"    {metadataName}.ValueWitnessTable->Destroy((void *){payloadName}, {metadataName});");
                    continue;
                }

                // Free GCHandle for non-escaping closures (callback fires synchronously).
                // For cdecl-wrapped escaping closures, Swift's `_SBClosureCtx` ARC box
                // owns the GCHandle once the P/Invoke returns: free here only if the
                // call never reached the Swift wrapper body (transfer flag still false).
                // Async+throwing closures still intentionally leak on this path — see
                // AsyncClosureHelper.RunAsync. Legacy SwiftClosureData escaping closures
                // (non-cdecl path) also leak, since no `_SBClosureCtx` is constructed.
                // Optional closures in Swift are always escaping by definition (no
                // @noescape Optional<Closure> exists), but the inner ClosureTypeSpec may
                // not have the escaping attribute because the ABI parser only propagates
                // it to top-level closure nodes, not those inside Optional wrappers.
                if (_env.ClosureHandler.IsClosure(argumentDecl))
                {
                    var closureTypeSpec = _env.ClosureHandler.GetClosureTypeSpec(argumentDecl)!;
                    var cleanupClosureCount = _env.MethodDecl.CSSignature.Skip(1).Count(_env.ClosureHandler.IsClosure);
                    bool isEffectivelyEscaping = WrapperValidation.IsEffectivelyEscaping(
                        closureTypeSpec, argumentDecl.SwiftTypeSpec, _env.ClosureHandler, _env.MethodDecl);

                    // Restore the @convention(c) [ThreadStatic] slot to the occupant captured before
                    // the call (EmitConventionCSlotSaveDeclarations). Restoring rather than clearing to
                    // null is what makes the single slot reentrancy-safe: an outer call whose callback
                    // synchronously re-entered the same method+param gets its delegate back, so its later
                    // invocations still dispatch correctly; at the outermost frame the saved value is the
                    // slot's pre-call null, so the reference is also released (no leak). Gated on the same
                    // UsesConventionCThreadStaticSlot predicate as the save/set/thunk sites.
                    if (UsesConventionCThreadStaticSlot(closureTypeSpec, cleanupClosureCount))
                    {
                        var baseName = GetConventionCCallbackName(csName);
                        csWriter.WriteLine($"{baseName}_del = {baseName}_delSaved;");
                    }
                    else if (_env.ClosureHandler.IsSupportedClosure(closureTypeSpec) &&
                        _env.ClosureHandler.RequiresThunk(closureTypeSpec, _env.EmissionSymbol, cleanupClosureCount) &&
                        !_env.ClosureHandler.IsAsyncClosure(closureTypeSpec) &&
                        !isEffectivelyEscaping)
                    {
                        csWriter.WriteLine($"if ({csName}Handle.IsAllocated) {csName}Handle.Free();");
                    }
                    else if (_env.MethodDecl.HasCdeclClosureMarshalling &&
                        _env.ClosureHandler.IsSupportedClosure(closureTypeSpec) &&
                        _env.ClosureHandler.RequiresThunk(closureTypeSpec, _env.EmissionSymbol, cleanupClosureCount) &&
                        !_env.ClosureHandler.IsAsyncClosure(closureTypeSpec) &&
                        isEffectivelyEscaping)
                    {
                        // Cdecl escaping closure: Swift owns the GCHandle once the wrapper
                        // body ran. If we never got there (Transferred still false), free
                        // here to close the alloc-but-no-call leak window.
                        csWriter.WriteLine($"if (!{csName}Transferred && {csName}Handle.IsAllocated) {csName}Handle.Free();");
                    }
                    else if (!_env.MethodDecl.HasCdeclClosureMarshalling &&
                        _env.ClosureHandler.IsSupportedClosure(closureTypeSpec) &&
                        _env.ClosureHandler.RequiresThunk(closureTypeSpec, _env.EmissionSymbol, cleanupClosureCount) &&
                        !_env.ClosureHandler.IsAsyncClosure(closureTypeSpec) &&
                        isEffectivelyEscaping)
                    {
                        // Legacy SwiftClosureData escaping closure: Swift's release of
                        // the closure deinits the `_SBClosureCtx` box and frees the
                        // GCHandle exactly once (when {csName}Box is non-zero). If we
                        // never reached the P/Invoke body (Transferred still false), we
                        // must release the box ourselves (which fires the deinit) and
                        // free the GCHandle directly when no box was allocated.
                        csWriter.WriteLines($$"""
                            if (!{{csName}}Transferred)
                            {
                                if ({{csName}}Box != IntPtr.Zero)
                                {
                                    SwiftClosureMarshaller.ReleaseBoxedContext({{csName}}Box);
                                }
                                else if ({{csName}}Handle.IsAllocated)
                                {
                                    {{csName}}Handle.Free();
                                }
                            }
                            """);
                    }
                }
            }

            // NOTE: Async non-frozen parameters are NOT released here.
            // They are kept alive by the GCHandle (in the typed holder's KeepAlives/CopyBuffers) until the callback fires.
            // This prevents SIGSEGV crashes caused by GC finalizing the parameter while Swift's
            // async Task is still pending and may access copy-on-write shared storage.
        }

        /// <summary>
        /// Emits the generic arguments setup.
        /// </summary>
        private void EmitGenericArguments(CSharpWriter csWriter)
        {
            foreach (var line in _syncPlan.GenericArgumentMarshallingLines)
                csWriter.WriteLine(line);
            csWriter.WriteLine();
        }

        /// <summary>
        /// After a P/Invoke call, writes back modified generic inout payloads to the caller's ref parameters.
        /// Without this, mutations made by Swift to ref generic parameters would be lost.
        /// </summary>
        /// <remarks>
        /// The writeback materializes each argument through its carrier, which can throw, and it runs
        /// after the call produced its result but before the body reads it. Reading the result is what
        /// hands its <c>+1</c> to a managed owner, so a method body passes
        /// <paramref name="releaseUnreadResult"/> and a throwing writeback releases the result here —
        /// the one point every owned result passes unread. The release runs only when Swift returned
        /// normally (it wrote nothing otherwise) and clears the live flag, so the finally only frees
        /// the storage. Constructors and failable factories own their results through paths of their own.
        /// <para><paramref name="unreadResultRelease"/> names the release for a body that holds its
        /// result in storage of its own (the ObjC-rooted helper's buffer) rather than in the plan's.</para>
        /// </remarks>
        private void EmitGenericInoutWriteback(CSharpWriter csWriter, bool releaseUnreadResult = false, string? unreadResultRelease = null)
        {
            // An initializer's result buffer is the constructor's own, not the method setup's.
            var indirect = _env.MethodDecl.IsConstructor ? null : _syncPlan.IndirectResultMethod;
            var unreadRelease = !releaseUnreadResult || _syncPlan.GenericInoutWritebackLines.Count == 0
                ? null
                : unreadResultRelease ?? indirect?.UnreadResultReleaseCode ?? _syncPlan.UnreadDirectResultReleaseCode;
            if (unreadRelease != null)
            {
                // The flag is set from the error carrier right after the call; without one, the
                // error carrier answers directly.
                bool tracksLive = indirect?.UnreadResultReleaseCode != null && indirect.TracksResultLive;
                var resultWritten = tracksLive ? "_cdeclResultLive" : _syncPlan.SwiftError?.SuccessCondition ?? "true";
                csWriter.WriteLine("try");
                csWriter.WriteLine("{");
                csWriter.Indent++;
                foreach (var line in _syncPlan.GenericInoutWritebackLines)
                    csWriter.WriteLine(line);
                csWriter.Indent--;
                csWriter.WriteLine("}");
                csWriter.WriteLine("catch");
                csWriter.WriteLine("{");
                csWriter.Indent++;
                csWriter.WriteLine("// The result was never read, so nothing owns it yet: release it before the exception leaves.");
                // With no error carrier the call cannot have failed, so the result is always there.
                bool guarded = resultWritten != "true";
                if (guarded)
                {
                    csWriter.WriteLine($"if ({resultWritten})");
                    csWriter.WriteLine("{");
                    csWriter.Indent++;
                }
                if (tracksLive)
                    csWriter.WriteLine("_cdeclResultLive = false;");
                foreach (var line in unreadRelease.Split('\n'))
                    csWriter.WriteLine(line.TrimEnd('\r'));
                if (guarded)
                {
                    csWriter.Indent--;
                    csWriter.WriteLine("}");
                }
                csWriter.WriteLine("throw;");
                csWriter.Indent--;
                csWriter.WriteLine("}");
            }
            else
            {
                foreach (var line in _syncPlan.GenericInoutWritebackLines)
                    csWriter.WriteLine(line);
            }
            // Blittable frozen-struct inout readbacks, collected when their stack buffer was emitted.
            foreach (var line in _cdeclFrozenStructInoutWritebacks)
                csWriter.WriteLine(line);
        }

        private void EmitStringInoutWritebackScopeStart(CSharpWriter csWriter, bool tracksUnadoptedObjCResult = false)
        {
            if (_stringInoutWritebacks.Count == 0) return;
            var names = new SyntheticNameScope(_wrapperSignature.Parameters.Select(p => p.Name)
                .Append(ReturnLocalName));
            _stringInoutCallCompletedName = names.Reserve("__stringInoutCallCompleted");
            csWriter.WriteLine($"bool {_stringInoutCallCompletedName} = false;");
            if (tracksUnadoptedObjCResult)
            {
                // NativeHandle is an inert return carrier. The base constructor adopts
                // it only after the helper returns, so a failed String writeback must
                // release the helper's still-owned +1 instead of stranding it.
                _stringInoutUnadoptedObjCResultName = names.Reserve("__stringInoutUnadoptedObjCResult");
                csWriter.WriteLine($"IntPtr {_stringInoutUnadoptedObjCResultName} = IntPtr.Zero;");
            }
            csWriter.WriteLine("try");
            EmitBodyStart(csWriter);
        }

        private void EmitStringInoutWritebackScopeEnd(CSharpWriter csWriter)
        {
            if (_stringInoutWritebacks.Count == 0) return;
            EmitBodyEnd(csWriter);
            csWriter.WriteLine("finally");
            EmitBodyStart(csWriter);
            csWriter.WriteLine($"if ({_stringInoutCallCompletedName})");
            EmitBodyStart(csWriter);
            if (_stringInoutUnadoptedObjCResultName != null)
            {
                csWriter.WriteLine("try");
                EmitBodyStart(csWriter);
            }
            MarshalPlanRenderer.RenderStatements(csWriter, _stringInoutWritebacks);
            if (_stringInoutUnadoptedObjCResultName != null)
            {
                EmitBodyEnd(csWriter);
                csWriter.WriteLine("catch");
                EmitBodyStart(csWriter);
                csWriter.WriteLine($"global::Swift.Runtime.Arc.UnknownObjectRelease({_stringInoutUnadoptedObjCResultName});");
                csWriter.WriteLine("throw;");
                EmitBodyEnd(csWriter);
            }
            EmitBodyEnd(csWriter);
            EmitBodyEnd(csWriter);
        }

        private void EmitProtocolWitnessTables(CSharpWriter csWriter)
        {
            foreach (var line in _syncPlan.WitnessTableStatements)
                csWriter.WriteLine(line);
            csWriter.WriteLine();
        }
    }

    /// <summary>How a <c>@_cdecl</c> wrapper's <c>inout</c> simple enum crosses (<see cref="WrapperEmitter.ClassifyCdeclInoutSimpleEnum"/>).</summary>
    internal enum CdeclInoutSimpleEnum
    {
        /// <summary>By reference to the caller's C# value, whose bits are Swift's.</summary>
        CallerValue,

        /// <summary>Through a buffer of the enum's Swift size, written and read by case.</summary>
        Buffer,
    }
}
