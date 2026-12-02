// Copyright (c) Microsoft Corporation.
// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System.CodeDom.Compiler;

namespace BindingsGeneration
{
    /// <summary>
    /// Represents a parameter with a type-safe marshalled type encoding.
    /// </summary>
    /// <param name="Type">The marshalled type of the parameter.</param>
    /// <param name="Name">The parameter name.</param>
    /// <param name="modifier">Optional modifier (e.g., "out", "ref").</param>
    /// <param name="CallExpression">Optional override for the call-site expression (e.g., "HelperClass.fieldName").
    /// When set, GetCallArgumentString uses this instead of Name for the call argument value.</param>
    public record Parameter(MarshalledType Type, string Name, string modifier = "", string? DefaultValue = null, string? CallExpression = null)
    {
        public string CallString() => $"{TypeString()} {Name}";

        /// <summary>
        /// The parameter's public C# type, with no name and no modifier. This is the type as it
        /// appears in the emitted declaration, so it is what an API-surface record must name.
        /// </summary>
        public string TypeString()
        {
            var typeStr = Type switch
            {
                MarshalledType.Existential(var containerType, var publicType) => publicType,
                MarshalledType.CdeclExistential(_, var publicType) => publicType,
                MarshalledType.SimpleEnum(var underlyingType, var enumTypeName) => enumTypeName,
                MarshalledType.ObjCBridged(var csTypeName) => csTypeName,
                MarshalledType.CdeclFrozenStruct(var cdeclFsType) => cdeclFsType,
                MarshalledType.CdeclClosureFuncPtr => "IntPtr",
                MarshalledType.CdeclClosureContext => "IntPtr",
                MarshalledType.AsyncThrowingContext => "IntPtr",
                MarshalledType.AsyncThrowingStartFunc(_, var asyncStartFuncType) => asyncStartFuncType,
                MarshalledType.NativeRemappedFrozen(var swiftWrapperType) => swiftWrapperType,
                MarshalledType.FrozenBuffer(var typeName) => typeName + ".Buffer",
                MarshalledType.ConventionCFuncPtr(var funcPtrType) => funcPtrType,
                MarshalledType.RawBufferPtr => "IntPtr",
                MarshalledType.RawBufferLen => "nint",
                MarshalledType.SwiftSelfTyped(var innerType) => $"SwiftSelf<{innerType}>",
                MarshalledType.AsyncCallbackType => "void*",
                MarshalledType.AsyncErrorCallbackType => "void*",
                MarshalledType.AsyncContextType => "void*",
                MarshalledType.AsyncTaskType => "IntPtr",
                MarshalledType.AsyncCancelKeyType => "long",
                MarshalledType.NonFrozenIntPtrType => "IntPtr",
                MarshalledType.EnumSafeHandleType => "IntPtr",
                MarshalledType.NativeRemappedNonFrozenType => "SafeHandle",
                MarshalledType.NonFrozenSafeHandleType { HandsOverCopy: true } => "IntPtr",
                MarshalledType.NonFrozenSafeHandleType => "SafeHandle",
                MarshalledType.SwiftClosureLegacyType => "SwiftClosureData",
                MarshalledType.BoolType => "bool",
                MarshalledType.SwiftSelfUntypedType => "SwiftSelf",
                MarshalledType.Simple(var csharpType) => csharpType,
                _ => "unknown"
            };
            return typeStr;
        }

        /// <summary>
        /// Returns the parameter string for P/Invoke declarations.
        /// Existential types use the container type (not the public interface type).
        /// </summary>
        public string PInvokeSignatureString() => Type switch
        {
            // The opaque existential (`Any`): the address of the container its lease boxed.
            MarshalledType.Existential { OpaqueByAddress: true } => $"IntPtr {Name}",
            // Existential types: use container type in P/Invoke declaration
            MarshalledType.Existential(var containerType, _) => $"{modifier} {containerType} {Name}",
            // @_cdecl existential: pass as IntPtr (pointer to pinned container, matches UnsafeRawPointer in Swift)
            MarshalledType.CdeclExistential(_, _) => $"IntPtr {Name}",
            // @_cdecl frozen struct: pass as IntPtr (pointer to marshalled buffer)
            MarshalledType.CdeclFrozenStruct => $"IntPtr {Name}",
            // @_cdecl tuple: pass as IntPtr (pointer to buffer with elements at ABI offsets)
            MarshalledType.CdeclTuple => $"IntPtr {Name}",
            // A consumed non-frozen struct: the address of the copy its hand-over lease holds.
            MarshalledType.NonFrozenSafeHandleType { HandsOverCopy: true } => $"IntPtr {Name}",
            // Bool requires explicit [MarshalAs] with LibraryImport + DisableRuntimeMarshalling
            MarshalledType.BoolType => $"{MarshallingHelpers.BoolPInvokeParamAttribute} {modifier} bool {Name}",
            // All other types delegate to SignatureString
            _ => SignatureString()
        };

        public string SignatureString() => Type switch
        {
            MarshalledType.AsyncCallbackType => $"{modifier} void* {Name}",
            MarshalledType.AsyncErrorCallbackType => $"{modifier} void* {Name}",
            MarshalledType.AsyncContextType => $"{modifier} void* {Name}",
            MarshalledType.AsyncTaskType => $"{modifier} IntPtr {Name}",
            // Async cancellation registry key — monotonic Int64, distinct from the GCHandle context.
            MarshalledType.AsyncCancelKeyType => $"{modifier} long {Name}",
            MarshalledType.NonFrozenIntPtrType => $"{modifier} IntPtr {Name}",
            // ObjC bridged types use IntPtr in P/Invoke
            MarshalledType.ObjCBridged => $"{modifier} IntPtr {Name}",
            // Enum values use IntPtr in Swift calling-convention P/Invoke (SafeHandle is non-blittable there).
            MarshalledType.EnumSafeHandleType => $"{modifier} IntPtr {Name}",
            // Simple enums (C# value types) use their underlying integer type in P/Invoke.
            MarshalledType.SimpleEnum(var underlyingType, _) => $"{modifier} {underlyingType} {Name}",
            // Existential protocol types: show public interface type in signature.
            MarshalledType.Existential(_, var publicType) => $"{modifier} {publicType} {Name}",
            // @_cdecl existential: same public type in wrapper signature
            MarshalledType.CdeclExistential(_, var publicType) => $"{modifier} {publicType} {Name}",
            // @_cdecl frozen struct: show public C# type in wrapper signature (not IntPtr)
            MarshalledType.CdeclFrozenStruct(var cdeclFsCsType) => $"{modifier} {cdeclFsCsType} {Name}",
            // Native-remapped types: URL uses SafeHandle, Data uses the actual Swift type
            MarshalledType.NativeRemappedNonFrozenType => $"{modifier} SafeHandle {Name}",
            MarshalledType.NativeRemappedFrozen(var swiftWrapperType) => $"{modifier} {swiftWrapperType} {Name}",
            // Async+throwing closure context pointer
            MarshalledType.AsyncThrowingContext => $"{modifier} IntPtr {Name}",
            // Async+throwing closure start function pointer
            MarshalledType.AsyncThrowingStartFunc(_, var asyncStartFuncType) =>
                $"{modifier} {asyncStartFuncType} {Name}",
            // Cdecl closure wrapper: func pointer and context as separate IntPtr params
            MarshalledType.CdeclClosureFuncPtr => $"{modifier} IntPtr {Name}",
            MarshalledType.CdeclClosureContext => $"{modifier} IntPtr {Name}",
            // UnsafeRawBufferPointer split: pointer half is IntPtr, length half is nint.
            MarshalledType.RawBufferPtr => $"{modifier} IntPtr {Name}",
            MarshalledType.RawBufferLen => $"{modifier} nint {Name}",
            // Frozen struct buffer type
            MarshalledType.FrozenBuffer(var typeName) => $"{modifier} {typeName}.Buffer {Name}",
            // @convention(c) function pointer — emit the full delegate* type
            MarshalledType.ConventionCFuncPtr(var funcPtrType) => $"{modifier} {funcPtrType} {Name}",
            // Typed SwiftSelf with generic parameter
            MarshalledType.SwiftSelfTyped(var innerType) => $"{modifier} SwiftSelf<{innerType}> {Name}",
            // Untyped SwiftSelf
            MarshalledType.SwiftSelfUntypedType => $"{modifier} SwiftSelf {Name}",
            // Non-frozen SafeHandle
            MarshalledType.NonFrozenSafeHandleType => $"{modifier} SafeHandle {Name}",
            // Legacy SwiftClosureData
            MarshalledType.SwiftClosureLegacyType => $"{modifier} SwiftClosureData {Name}",
            // Bool
            MarshalledType.BoolType => $"{modifier} bool {Name}",
            // Catch-all: use the C# type name directly
            MarshalledType.Simple(var csharpType) => $"{modifier} {csharpType} {Name}",
            _ => $"{modifier} unknown {Name}"
        };
    }

    /// <summary>
    /// Represents a signature.
    /// </summary>
    /// <summary>
    /// The field types of the sequential struct that carries a tuple a direct Swift-convention import
    /// returns by value. The struct converts implicitly to the tuple, so the wrapper that reads the
    /// result is the same whether the import declares the tuple or its carrier.
    /// </summary>
    public sealed record DirectTupleCarrier(IReadOnlyList<string> FieldTypes)
    {
        /// <summary>The declaration of the carrier struct named <paramref name="name"/>.</summary>
        public string Declaration(string name)
        {
            var items = Enumerable.Range(1, FieldTypes.Count).Select(i => $"Item{i}").ToList();
            var tuple = $"({string.Join(", ", FieldTypes)})";
            var text = new System.Text.StringBuilder();
            text.AppendLine("[global::System.Runtime.InteropServices.StructLayout(global::System.Runtime.InteropServices.LayoutKind.Sequential)]");
            text.AppendLine($"internal struct {name}");
            text.AppendLine("{");
            for (int i = 0; i < FieldTypes.Count; i++)
                text.AppendLine($"    public {FieldTypes[i]} {items[i]};");
            text.AppendLine($"    public static implicit operator {tuple}({name} carrier) => ({string.Join(", ", items.Select(item => "carrier." + item))});");
            text.Append('}');
            return text.ToString();
        }
    }

    /// <param name="ReturnType"></param>
    /// <param name="Parameters"></param>
    public record Signature(string ReturnType, IReadOnlyList<Parameter> Parameters)
    {
        /// <summary>
        /// True when a baseline-shaped async closure parameter had to fall back to the
        /// AnyType placeholder because the containing member never reached the async
        /// (context, startFunc) bridge. Such a P/Invoke is unusable — the placeholder is
        /// not a marshallable type — so the write site refuses it rather than emitting a
        /// declaration the C# compiler will reject. The flag rides on the signature (and
        /// not as a throw from the builder) because candidate signatures are built
        /// speculatively by the existential-bypass and operator paths, which must be able
        /// to inspect and discard a signature without unwinding emission.
        /// </summary>
        public bool HasUnbridgeableAsyncClosureParameter { get; init; }

        /// <summary>
        /// The carrier of the tuple a direct Swift-convention import returns by value (see
        /// <see cref="TupleHandler.GetDirectCarrierFieldTypes"/>), or null. <see cref="ReturnType"/>
        /// keeps the tuple type, which is what the wrapper reads; only the import is declared with
        /// the carrier, by <see cref="WithResultTupleCarrier"/>.
        /// </summary>
        public DirectTupleCarrier? ResultTupleCarrier { get; init; }

        /// <summary>
        /// The import's return type with a tuple result carried by its struct, and the declaration of
        /// that struct, named after <paramref name="importName"/> so that it is declared beside its own
        /// import and no two imports share one.
        /// </summary>
        public (string ReturnType, IReadOnlyList<string> CarrierDeclarations) WithResultTupleCarrier(string importName)
        {
            if (ResultTupleCarrier is not { } carrier)
                return (ReturnType, Array.Empty<string>());
            var name = $"{importName}_ResultTuple";
            return (name, new[] { carrier.Declaration(name) });
        }

        public bool ContainsPlaceholder =>
        Parameters.Any(p => p.Type.ContainsAnyTypePlaceholder())
        || ReturnType.Contains(TypeDatabaseExtensions.AnyType.CSharpTypeName.FullyQualifiedName);
        public string ParametersString() => string.Join(", ", Parameters.Select(p =>
            p.DefaultValue != null ? $"{p.SignatureString()} = {p.DefaultValue}" : p.SignatureString()));

        /// <summary>
        /// Returns the parameters string without any default values.
        /// Used by failable factory (TryCreate) where trailing 'out' param makes defaults invalid.
        /// </summary>
        public string ParametersStringWithoutDefaults() => string.Join(", ", Parameters.Select(p => p.SignatureString()));

        /// <summary>
        /// The parameter types as an API-surface record sees them: public type, no parameter name,
        /// no default value, but keeping any <c>ref</c>/<c>out</c> modifier — C#'s own overload
        /// identity treats those as distinguishing, so dropping them could collapse two distinct
        /// emitted members onto one manifest key.
        /// </summary>
        public IEnumerable<string> ApiSurfaceParameterTypes() => Parameters.Select(p =>
            string.IsNullOrWhiteSpace(p.modifier) ? p.TypeString() : $"{p.modifier.Trim()} {p.TypeString()}");

        /// <summary>
        /// Returns the parameters string with optional per-parameter attribute prefixes.
        /// Used to emit [OriginalSwiftType] attributes on AnyType-fallback parameters.
        /// </summary>
        /// <param name="paramAttributes">Map of parameter name to attribute string, or null for default behavior.</param>
        public string ParametersString(IReadOnlyDictionary<string, string>? paramAttributes)
        {
            if (paramAttributes == null || paramAttributes.Count == 0) return ParametersString();
            return string.Join(", ", Parameters.Select(p =>
            {
                var prefix = paramAttributes.TryGetValue(p.Name, out var attr) ? attr + " " : "";
                var defaultSuffix = p.DefaultValue != null ? $" = {p.DefaultValue}" : "";
                return prefix + p.SignatureString() + defaultSuffix;
            }));
        }

        /// <summary>
        /// Returns the parameters string for P/Invoke declarations, where existential types
        /// use container types instead of public interface types.
        /// </summary>
        /// <remarks>
        /// Deduplicates the declaration identifiers so a synthetic parameter injected by the
        /// emitter (resultPtr, errorPtr, hasValuePtr, swiftIndirectResult, …) cannot collide with
        /// a user-named Swift parameter and produce CS0100 (duplicate parameter name). C# P/Invoke
        /// calls are positional, so the declaration identifier is cosmetic — we rename the rendered
        /// duplicate WITHOUT touching <see cref="Parameter.Name"/>, which <see cref="CallArgumentsString"/>
        /// relies on. The first occurrence keeps its name, so the non-colliding case is byte-identical.
        /// </remarks>
        public string PInvokeParametersString()
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            return string.Join(", ", Parameters.Select(p =>
            {
                if (seen.Add(p.Name)) return p.PInvokeSignatureString();
                string candidate;
                for (var i = 1; !seen.Add(candidate = $"{p.Name}__{i}"); i++) { }
                return (p with { Name = candidate }).PInvokeSignatureString();
            }));
        }

        /// <summary>
        /// The positional argument list for the P/Invoke call.
        /// </summary>
        /// <param name="bodyScope">
        /// When given, the scope that owns the identifiers of the emitting member's body. One
        /// argument shape — an ObjC-bridged parameter — reads a local the body declares beside the
        /// parameters rather than the parameter itself, so the reading site and the declaring site
        /// have to agree on its spelling. Minting is idempotent per spelling, so both ask this scope
        /// independently and get one answer. Callers whose body locals are already named through the
        /// parameter's marshalling base pass nothing and the plain derivation is used.
        /// </param>
        public string CallArgumentsString(SyntheticLocalNames? bodyScope = null, SyntheticLocalNames? leaseScope = null)
            => string.Join(", ", Parameters.Select(p => GetCallArgumentString(p, bodyScope, leaseScope)));

        /// <summary>
        /// The identifier an ObjC-bridged parameter's handle local takes in the emitting member's
        /// body. Kept here so the site that declares it and the call site that reads it derive it
        /// the same way. A member with no <paramref name="bodyScope"/> gets the plain derivation.
        /// </summary>
        public static string ObjCHandleLocalName(Parameter parameter, SyntheticLocalNames? bodyScope = null)
            => bodyScope?.LocalComposed($"{parameter.Name}Handle") ?? $"{parameter.Name}Handle";

        public static string GetCallArgumentString(Parameter parameter, SyntheticLocalNames? bodyScope = null, SyntheticLocalNames? leaseScope = null)
        {
            return parameter switch
            {
                // A consumed non-frozen struct: the copy the lease declared before the call holds,
                // never the caller's own payload (see NonFrozenSafeHandleType.HandsOverCopy).
                { Type: MarshalledType.NonFrozenSafeHandleType { HandsOverCopy: true } } =>
                    $"{ValueHandOverLeaseName(parameter, leaseScope)}.Pointer",
                { Type: MarshalledType.NonFrozenSafeHandleType } => $"{parameter.Name}.Payload",
                { Type: MarshalledType.EnumSafeHandleType } => $"{parameter.Name}.Payload.DangerousGetHandle()",
                // Simple enums: cast to underlying integer type for P/Invoke, through the enum's guard
                // when a case is floored above it (refused before Swift traps on it).
                { Type: MarshalledType.SimpleEnum(var underlyingType, _) simpleEnum } =>
                    SimpleEnumCaseFloors.ToNative(simpleEnum.CaseFloorGuard, underlyingType, parameter.Name),
                // A boxed `any Error`: the box the error's container holds in its first word. The
                // container read borrows the box; a consumed one is retained by a lease declared
                // before the call (see ExistentialArgumentLease), so a throw before native entry
                // rolls the retain back.
                // The opaque existential (`Any`): the address of the container its lease boxed
                // (see OpaqueExistentialArgument), which Swift takes by address.
                { Type: MarshalledType.Existential { OpaqueByAddress: true } } =>
                    $"{ExistentialArgumentLeaseName(parameter, leaseScope)}.Pointer",
                { Type: MarshalledType.Existential existentialType } when existentialType.BoxedError =>
                    existentialType.HandedOverToCallee
                        ? $"{ExistentialArgumentLeaseName(parameter, leaseScope)}.Pointer"
                        : BoxedErrorRead(parameter.Name),
                // A single-protocol argument the factory builds (a proxy, a boxable conformer, or a
                // plain C# implementation it wraps) and every consumed composition: the lease
                // declared before the call holds it (GetExistentialArgumentLease). A borrowed lease
                // keeps the proxy that owns the payload alive and destroys a boxed conformer's +1
                // once the call returns; an owned one mints the +1 the callee consumes and destroys
                // it if anything throws before native entry.
                { Type: MarshalledType.Existential existentialType } when IsExistentialHeldByLease(parameter) =>
                    NarrowToClassCarrier(existentialType, $"{ExistentialArgumentLeaseName(parameter, leaseScope)}.Container"),
                { Type: MarshalledType.Existential(var containerType, _) existentialType } =>
                    NarrowToClassCarrier(
                        existentialType,
                        $"((Swift.Runtime.ISwiftExistentialConvertible<{WireSourceContainerType(containerType, existentialType)}>){parameter.Name}).GetExistentialContainer()"),
                // @_cdecl existential: pass pointer to pinned container
                { Type: MarshalledType.CdeclExistential(_, _) } =>
                    $"{parameter.Name}Ptr",
                // @_cdecl frozen struct: use the marshalled pointer local variable
                { Type: MarshalledType.CdeclFrozenStruct } => $"{parameter.Name}Ptr",
                // @_cdecl tuple: use the marshalled buffer pointer
                { Type: MarshalledType.CdeclTuple } => $"{parameter.Name}Ptr",
                { Type: MarshalledType.NonFrozenIntPtrType } => $"{parameter.Name}Handle",
                // UnsafeRawBufferPointer pointer half: pinned via fixed block inside WrapperEmitter;
                // local variable name is {SourceCsName}PinnedPtr (byte*), cast to IntPtr for P/Invoke.
                { Type: MarshalledType.RawBufferPtr(var rawBufSrc) } => $"(IntPtr){rawBufSrc}PinnedPtr",
                // UnsafeRawBufferPointer length half: span.Length is int, cast to nint.
                { Type: MarshalledType.RawBufferLen(var rawBufLenSrc) } => $"(nint){rawBufLenSrc}.Length",
                // Handle .Buffer params: ref modifier uses BufferRef (ref-returning property) for in-place mutation
                { Type: MarshalledType.FrozenBuffer, modifier: "ref" } => $"ref {parameter.Name}Disposable.BufferRef",
                { Type: MarshalledType.FrozenBuffer } => $"{parameter.Name}Disposable.Buffer",
                { Type: MarshalledType.AsyncCallbackType } => parameter.CallExpression ?? parameter.Name,
                { Type: MarshalledType.AsyncErrorCallbackType } => parameter.CallExpression ?? parameter.Name,
                { Type: MarshalledType.AsyncContextType } => "null",
                { Type: MarshalledType.AsyncTaskType } => $"GCHandle.ToIntPtr({parameter.Name})",
                // Async cancellation key: pass the monotonic key local directly (no GCHandle conversion).
                { Type: MarshalledType.AsyncCancelKeyType } => parameter.Name,
                { modifier: "out" } => $"out var {parameter.Name}",
                { modifier: "ref" } => $"ref {parameter.Name}",
                // Handle escaping closures: parameter is SwiftClosureData, variable is {name}Closure
                { Type: MarshalledType.SwiftClosureLegacyType } => $"{parameter.Name}Closure",
                // Cdecl closure: func pointer — uses Handle.IsAllocated guard for optional nil safety.
                { Type: MarshalledType.CdeclClosureFuncPtr(var callbackName, var sourceCsName) } =>
                    $"{sourceCsName}Handle.IsAllocated ? (IntPtr)s_{callbackName} : IntPtr.Zero",
                // Cdecl closure: context — same Handle.IsAllocated guard for consistency.
                { Type: MarshalledType.CdeclClosureContext(var sourceCsName) } =>
                    $"{sourceCsName}Handle.IsAllocated ? GCHandle.ToIntPtr({sourceCsName}Handle) : IntPtr.Zero",
                // Handle async+throwing closure context
                { Type: MarshalledType.AsyncThrowingContext(var paramName) } =>
                    $"{paramName}ContextPtr",
                // Handle async+throwing closure start function
                { Type: MarshalledType.AsyncThrowingStartFunc(var callbackName, _) } =>
                    $"s_{callbackName}_Start",
                // Handle @convention(c) closure function pointers
                { Type: MarshalledType.ConventionCFuncPtr } =>
                    parameter.Name.EndsWith("FuncPtr") ? parameter.Name : $"{parameter.Name}FuncPtr",
                // ObjC bridged types: extract Handle from the .NET iOS binding object
                { Type: MarshalledType.ObjCBridged } => ObjCHandleLocalName(parameter, bodyScope),
                // Native-remapped types (URL, Data): use the converted Swift variable
                { Type: MarshalledType.NativeRemappedNonFrozenType } => $"{parameter.Name}Swift.Payload",
                { Type: MarshalledType.NativeRemappedFrozen } => $"{parameter.Name}Swift",
                // ObjC-rooted class self: Handle IS the object pointer (no buffer dereference)
                { Name: "_selfClassObjC" } => LiveHandleExpressions.ObjCSelf(),
                // Instance methods on free-function wrapper paths pass self as explicit IntPtr.
                // SwiftClassHandle: DangerousGetHandle() IS the Swift object pointer (no dereference).
                { Name: "_selfClass" } => "_handle.DangerousGetHandle()",
                { Name: "_selfFixed" } => "(IntPtr)__self",
                { Name: "_self", Type: MarshalledType.Simple("IntPtr") } => "_payload.DangerousGetHandle()",
                // Generic type metadata: local is TypeMetadata struct, P/Invoke expects IntPtr.
                // Use .Handle to extract the IntPtr from the TypeMetadata local.
                { Type: MarshalledType.Simple("IntPtr") } when parameter.Name.EndsWith("Metadata")
                    => $"{parameter.Name}.Handle",
                // Implicit trailing metadata for generic @_silgen_name wrappers:
                // reuse the same TypeMetadata variable's Handle as the explicit metadata.
                { Type: MarshalledType.Simple("IntPtr") } when parameter.Name.EndsWith("Implicit")
                    => $"{parameter.Name.Replace("Implicit", "")}.Handle",
                // Protocol witness table: local is ProtocolWitnessTable struct, P/Invoke expects IntPtr.
                // Use .Handle to extract the IntPtr. Same pattern as TypeMetadata fix.
                { Type: MarshalledType.Simple("IntPtr") } when parameter.Name.EndsWith("PWT")
                    => $"{parameter.Name}.Handle",
                // Self register supplied by the emitter rather than by a call-site local — the
                // class metatype self of a static member or allocating initializer.
                { Type: MarshalledType.SwiftSelfUntypedType, CallExpression: { } selfExpression }
                    => selfExpression,
                _ => parameter.Name
            };
        }

        /// <summary>
        /// Returns true if a public-facing existential type name represents a generated protocol
        /// interface (e.g., "IFoo" or cross-module-qualified "OtherModule.IFoo"). Used to gate
        /// the GetOrCreate-with-wrap-fallback emission so plain C# implementations of the
        /// interface are auto-wrapped at the call site. Strips any namespace prefix before
        /// checking the conventional 'I' + uppercase letter prefix so that cross-module
        /// dependency protocols are recognized along with same-module ones.
        /// </summary>
        private static bool IsExistentialInterfacePublicType(string publicType)
        {
            // Judge the interface's own name: a constrained generic interface (`Mod.IP<Swift.Int>`)
            // carries dotted type arguments the last-dot split would otherwise land inside.
            var genericStart = publicType.IndexOf('<');
            if (genericStart > 0)
                publicType = publicType[..genericStart];
            var lastDot = publicType.LastIndexOf('.');
            var unqualified = lastDot < 0 ? publicType : publicType[(lastDot + 1)..];
            return unqualified.Length > 1 && unqualified[0] == 'I' && char.IsUpper(unqualified[1]);
        }

        /// <summary>
        /// The local a consumed non-frozen struct's value hand-over lease is declared as. Both the
        /// declaring site and the call site derive it from the parameter and the member's
        /// <paramref name="leaseScope"/>, which reserves it against every identifier the member's
        /// parameters occupy in its body; a member with no scope gets the plain derivation.
        /// </summary>
        public static string ValueHandOverLeaseName(Parameter parameter, SyntheticLocalNames? leaseScope = null)
        {
            var preferred = $"{NameProvider.StripVerbatimPrefix(parameter.Name)}OwnedTransfer";
            return leaseScope?.LocalComposed(preferred) ?? preferred;
        }

        /// <summary>
        /// The local a parameter's existential argument lease is declared as. Both the declaring
        /// site and the call site derive it from the parameter and the member's
        /// <paramref name="leaseScope"/>, which reserves it against every identifier the member's
        /// parameters occupy in its body; a member with no scope gets the plain derivation.
        /// </summary>
        public static string ExistentialArgumentLeaseName(Parameter parameter, SyntheticLocalNames? leaseScope = null)
        {
            var preferred = parameter.Type is MarshalledType.Existential { BoxedError: true }
                ? $"{parameter.Name}ErrorTransfer"
                : $"{parameter.Name}ExistentialLease";
            return leaseScope?.LocalComposed(preferred) ?? preferred;
        }

        /// <summary>
        /// True when this argument reaches the call through the lease
        /// <see cref="GetExistentialArgumentLease"/> declares for it and the call reads its
        /// container: a factory-built single-protocol argument, borrowed or consumed, or a consumed
        /// composition. A consumed <c>any Error</c> also has a lease, but the call reads its box.
        /// </summary>
        public static bool IsExistentialHeldByLease(Parameter parameter)
            => IsFactoryBuiltArity1Existential(parameter, out _) || IsConsumedComposition(parameter, out _);

        /// <summary>
        /// A single-protocol existential argument the container factory builds: one with a proxy to
        /// wrap a plain C# implementation, or an interface a Swift-vended or boxable conformer
        /// implements. A known proxy class settles it outright: a protocol whose interface name does
        /// not read as <c>I</c> + uppercase (<c>_Foo</c> → <c>I_Foo</c>) must not fall to the
        /// borrowed cast, which reads the value's own container and so ignores which protocol it is
        /// passed as.
        /// </summary>
        private static bool IsFactoryBuiltArity1Existential(Parameter parameter, out MarshalledType.Existential existentialType)
        {
            if (parameter.Type is MarshalledType.Existential(var containerType, var publicType) existential
                && !existential.BoxedError
                && IsArity1ExistentialContainer(containerType, existential)
                && (existential.ProxyClassName != null || IsExistentialInterfacePublicType(publicType)))
            {
                existentialType = existential;
                return true;
            }
            existentialType = null!;
            return false;
        }

        /// <summary>
        /// A composition (EC2+) argument handed to a callee that releases it. The only C# type
        /// implementing a composition interface is a Swift-vended proxy whose
        /// <c>GetExistentialContainer()</c> borrows its stored bytes, so passing them unchanged would
        /// alias the proxy's sole +1 and the callee's release would over-release it: the call passes
        /// an independent mint instead.
        /// <para>Arity-1 well-known carriers (a boxed <c>any Error</c> aside) are deliberately not
        /// routed here even when handed over. The arity-generic mint picks its metadata from the
        /// container's word count alone, and a well-known one-word carrier does not lay its
        /// remaining words out the way that metadata's value witness reads them; EC0 (bare Any)
        /// carries no witness table at all and is excluded by the shared ownership gate. Both keep
        /// the borrowed cast until their own carrier-specific retain is wired up.</para>
        /// </summary>
        private static bool IsConsumedComposition(Parameter parameter, out MarshalledType.Existential existentialType)
        {
            if (parameter.Type is MarshalledType.Existential(var containerType, _) existential
                && existential.HandedOverToCallee
                && !existential.BoxedError
                && !containerType.EndsWith("ExistentialContainer1", StringComparison.Ordinal)
                && ExistentialHandler.IsOwnedExistentialContainerType(containerType))
            {
                existentialType = existential;
                return true;
            }
            existentialType = null!;
            return false;
        }

        /// <summary>
        /// The statement that declares a parameter's existential argument lease before the call, or
        /// null when its argument needs none. Every body that renders <see cref="CallArgumentsString"/>
        /// for a direct Swift-convention call writes these first, in the same scope as the call: the
        /// <c>using</c> declaration disposes the lease once the call (and any <c>return</c> reading
        /// it) is done, and on every exception path out of the scope.
        /// <list type="bullet">
        /// <item><description>A borrowed single-protocol argument holds a
        /// <c>BorrowedExistentialArgument</c>: it keeps the proxy alive across the call and destroys
        /// a boxed conformer's +1 afterwards. A consumer-owned carrier (a non-retaining setter
        /// reached through a borrowing frame) begins it on the consumer-owned lane, whose memo roots
        /// the proxy.</description></item>
        /// <item><description>A consumed single-protocol or composition argument holds an
        /// <c>OwnedExistentialArgument</c>, which mints the +1 the callee releases. A consumed
        /// <c>any Error</c> holds an <c>OwnedArgument.ObjectTransfer</c> retaining the box. Both set
        /// <see cref="ExistentialArgumentLease.CompletesOnNativeReturn"/>: the body completes them
        /// straight after the call, so the callee keeps the count, and an earlier throw (a later
        /// argument's conversion, its own lease, entry resolution) destroys it.</description></item>
        /// </list>
        /// </summary>
        public static ExistentialArgumentLease? GetExistentialArgumentLease(Parameter parameter, SyntheticLocalNames? leaseScope = null)
        {
            if (parameter.Type is not MarshalledType.Existential existentialType)
                return null;
            var name = ExistentialArgumentLeaseName(parameter, leaseScope);
            if (existentialType.OpaqueByAddress)
            {
                // Boxed into native memory before the call. A consuming callee takes the box, so the
                // lease is completed straight after the call and then only frees the memory; a
                // borrowing one leaves it to the lease to destroy.
                return new ExistentialArgumentLease(name,
                    $"using var {name} = global::Swift.Runtime.OpaqueExistentialArgument.Begin({parameter.Name});",
                    CompletesOnNativeReturn: existentialType.HandedOverToCallee);
            }
            if (existentialType.BoxedError)
            {
                return existentialType.HandedOverToCallee
                    ? new ExistentialArgumentLease(name,
                        $"using var {name} = new global::Swift.Runtime.OwnedArgument.ObjectTransfer({BoxedErrorRead(parameter.Name)}, {parameter.Name});",
                        CompletesOnNativeReturn: true)
                    : null;
            }
            if (IsConsumedComposition(parameter, out var composition))
            {
                return new ExistentialArgumentLease(name,
                    $"using var {name} = global::Swift.Runtime.OwnedExistentialArgument.BeginComposition<{composition.PublicType}, {composition.ContainerType}>({parameter.Name});",
                    CompletesOnNativeReturn: true);
            }
            if (!IsFactoryBuiltArity1Existential(parameter, out var single))
                return null;
            var publicType = single.PublicType;
            // A non-retaining sink roots an auto-wrapped proxy through the implementation's memo, so
            // the lane matters only where there is a proxy to wrap with.
            var consumerOwned = single.ConsumerOwnsCarrier && single.ProxyClassName != null;
            var wrap = single.ProxyClassName != null
                ? $"static __v => new {single.ProxyClassName}(__v{NonRetainingSinkLane.ProxyOwnershipArgument(single.ConsumerOwnsCarrier)})"
                : null;
            if (single.HandedOverToCallee)
            {
                var classBound = single.ClassBoundArity1 ? "true" : "false";
                var begin = (consumerOwned, wrap) switch
                {
                    (true, not null) => $"global::Swift.Runtime.OwnedExistentialArgument.BeginConsumerOwned<{publicType}>({parameter.Name}, {wrap}, classBoundCarrier: {classBound})",
                    (_, not null) => $"global::Swift.Runtime.OwnedExistentialArgument.Begin<{publicType}>({parameter.Name}, {wrap}, classBoundCarrier: {classBound})",
                    _ => $"global::Swift.Runtime.OwnedExistentialArgument.Begin<{publicType}>({parameter.Name}, classBoundCarrier: {classBound})",
                };
                return new ExistentialArgumentLease(name, $"using var {name} = {begin};", CompletesOnNativeReturn: true);
            }
            var borrow = (consumerOwned, wrap) switch
            {
                (true, not null) => $"global::Swift.Runtime.BorrowedExistentialArgument.BeginConsumerOwned<{publicType}>({parameter.Name}, {wrap})",
                (_, not null) => $"global::Swift.Runtime.BorrowedExistentialArgument.Begin<{publicType}>({parameter.Name}, {wrap})",
                _ => $"global::Swift.Runtime.BorrowedExistentialArgument.Begin<{publicType}>({parameter.Name})",
            };
            return new ExistentialArgumentLease(name, $"using var {name} = {borrow};", CompletesOnNativeReturn: false);
        }

        private static string BoxedErrorRead(string name)
            => $"((Swift.Runtime.ISwiftExistentialConvertible<Swift.Runtime.ExistentialContainer1>){name}).GetExistentialContainer().Payload0";

        /// <summary>
        /// True when the parameter's wire container is the single-protocol carrier — either the
        /// five-word opaque container or, for a class-constrained protocol, the two-word class
        /// carrier the direct call declares in its place. Both are built by the same
        /// arity-1 factories, so they share the call-argument arm.
        /// </summary>
        private static bool IsArity1ExistentialContainer(string containerType, MarshalledType.Existential existentialType)
            => containerType == "Swift.Runtime.ExistentialContainer1" || existentialType.ClassBoundArity1;

        /// <summary>
        /// The container type the factories and the proxy's own
        /// <c>ISwiftExistentialConvertible</c> conformance speak in. A class-constrained
        /// parameter's wire type is the two-word carrier, but everything upstream of the call still
        /// produces the opaque container, so the source expression keeps the opaque type and is
        /// narrowed at the boundary.
        /// </summary>
        private static string WireSourceContainerType(string containerType, MarshalledType.Existential existentialType)
            => existentialType.ClassBoundArity1 ? "Swift.Runtime.ExistentialContainer1" : containerType;

        /// <summary>
        /// Narrows an opaque single-protocol container down to the two-word
        /// <c>[classRef][witnessTable]</c> value a class-constrained protocol existential is on the
        /// wire. Swift passes <c>any P</c> where <c>P</c> is <c>AnyObject</c>-constrained as a
        /// loadable pair in registers, not as the five-word opaque container by reference, so the
        /// call argument has to be the pair. The narrowing moves no ownership: whatever count the
        /// source expression minted (or borrowed) rides on word 0 into the callee.
        /// </summary>
        private static string NarrowToClassCarrier(MarshalledType.Existential existentialType, string containerExpression)
            => existentialType.ClassBoundArity1
                ? $"Swift.Runtime.ClassExistentialContainer1.FromExistentialContainer1({containerExpression})"
                : containerExpression;
    }

    /// <summary>
    /// A lease a direct call's existential argument is held by for the duration of the call; see
    /// <see cref="Signature.GetExistentialArgumentLease"/>.
    /// </summary>
    /// <param name="Name">The local the lease is declared as.</param>
    /// <param name="Declaration">The <c>using</c> declaration written before the call.</param>
    /// <param name="CompletesOnNativeReturn">True when the body must call <c>Complete()</c> on it
    /// straight after the call, because the callee consumed the count it holds.</param>
    public sealed record ExistentialArgumentLease(string Name, string Declaration, bool CompletesOnNativeReturn);

    /// <summary>
    /// Base class for signature builders that provides common fields and methods.
    /// </summary>
    public abstract class SignatureBuilderBase
    {
        /// <summary>The return type of the method.</summary>
        protected string _returnType = "invalid";

        /// <summary>The list of parameters.</summary>
        protected readonly List<Parameter> _parameters = new();

        /// <summary>The method environment.</summary>
        protected readonly MethodEnvironment _env;

        /// <summary>Merged generic context for resolving type-level + method-level generic parameters.</summary>
        protected readonly GenericContext _genericContext;

        /// <summary>
        /// Set by a builder that had to degrade a baseline-shaped async closure parameter
        /// to the AnyType placeholder. Surfaces on the built <see cref="Signature"/>.
        /// </summary>
        protected bool _hasUnbridgeableAsyncClosure;

        /// <summary>
        /// The carrier of the tuple a direct Swift-convention import returns. Surfaces on the built
        /// <see cref="Signature"/>.
        /// </summary>
        protected DirectTupleCarrier? _resultTupleCarrier;

        /// <summary>
        /// Initializes a new instance of the <see cref="SignatureBuilderBase"/> class.
        /// </summary>
        /// <param name="env">The method environment.</param>
        protected SignatureBuilderBase(MethodEnvironment env)
        {
            _env = env;
            _genericContext = env.ParentDecl is TypeDecl parentType
                ? GenericContext.FromMethodInType(env.MethodDecl, parentType)
                : GenericContext.FromMethod(env.MethodDecl);
        }

        /// <summary>
        /// Builds the signature, deduplicating any parameter name collisions.
        /// </summary>
        /// <returns>The signature.</returns>
        public Signature Build()
        {
            DeduplicateParameterNames();
            return new Signature(_returnType, _parameters.ToArray())
            {
                HasUnbridgeableAsyncClosureParameter = _hasUnbridgeableAsyncClosure,
                ResultTupleCarrier = _resultTupleCarrier,
            };
        }

        /// <summary>
        /// Deduplicates parameter names by appending _N suffix when collisions exist.
        /// This handles cases like SwiftIndirectResult 'result' colliding with a method parameter 'result'.
        /// </summary>
        private void DeduplicateParameterNames() => DeduplicateParameterNames(_parameters);

        /// <summary>
        /// Deduplicates parameter names by appending _N suffix when collisions exist.
        /// Avoids generating names that collide with existing parameters.
        /// </summary>
        internal static void DeduplicateParameterNames(List<Parameter> parameters)
        {
            // Collect all names that appear more than once
            var nameCount = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var param in parameters)
            {
                nameCount.TryGetValue(param.Name, out var count);
                nameCount[param.Name] = count + 1;
            }

            var duplicateNames = nameCount.Where(kvp => kvp.Value > 1).Select(kvp => kvp.Key).ToHashSet();
            if (duplicateNames.Count == 0)
                return;

            // Build set of ALL names (including non-duplicates) to avoid collisions
            // e.g. params [value, value_1, value] must not produce [value, value_1, value_1]
            var allNames = new HashSet<string>(StringComparer.Ordinal);
            foreach (var param in parameters)
                allNames.Add(param.Name);

            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < parameters.Count; i++)
            {
                var param = parameters[i];
                if (!duplicateNames.Contains(param.Name))
                {
                    seen.Add(param.Name);
                    continue;
                }

                if (seen.Add(param.Name))
                    continue; // First occurrence keeps its name

                // Find a unique suffix that doesn't collide with any existing name
                var suffix = 1;
                var candidate = $"{param.Name}_{suffix}";
                while (allNames.Contains(candidate))
                {
                    suffix++;
                    candidate = $"{param.Name}_{suffix}";
                }

                parameters[i] = param with { Name = candidate };
                allNames.Add(candidate);
            }
        }

        /// <summary>
        /// Sets the return type of the method.
        /// </summary>
        /// <param name="returnType">The return type.</param>
        protected void SetReturnType(string returnType)
        {
            _returnType = returnType;
        }

        /// <summary>
        /// Adds a parameter to the signature with a MarshalledType.
        /// </summary>
        /// <param name="type">The marshalled type of the parameter.</param>
        /// <param name="name">The parameter name.</param>
        /// <param name="modifier">Optional parameter modifier (e.g., "out").</param>
        protected void AddParameter(MarshalledType type, string name, string modifier = "")
        {
            _parameters.Add(new Parameter(type, name, modifier));
        }

        /// <summary>
        /// Adds a parameter to the signature using a string type name (wraps in MarshalledType.Simple).
        /// Intercepts "bool" to use MarshalledType.Bool for correct [MarshalAs] handling.
        /// </summary>
        /// <param name="type">The C# type name.</param>
        /// <param name="name">The parameter name.</param>
        /// <param name="modifier">Optional parameter modifier (e.g., "out").</param>
        protected void AddParameter(string type, string name, string modifier = "")
        {
            var marshalledType = MarshallingHelpers.IsBoolType(type) ? MarshalledType.Bool : new MarshalledType.Simple(type);
            _parameters.Add(new Parameter(marshalledType, name, modifier));
        }
    }

    /// <summary>
    /// Builds the wrapper method signature (C# public API).
    /// Uses TypeProjectionFactory for type projection, with legacy fallbacks
    /// for generic type parameters, bound generics, and protocol-kind types.
    /// </summary>
    public class WrapperSignatureBuilder : SignatureBuilderBase
    {
        private readonly TypeProjectionFactory _factory = new();

        /// <summary>
        /// Initializes a new instance of the <see cref="WrapperSignatureBuilder"/> class.
        /// </summary>
        /// <param name="env">The method environment.</param>
        public WrapperSignatureBuilder(MethodEnvironment env) : base(env)
        {
        }

        /// <summary>
        /// Handles the return type of the method.
        /// </summary>
        public void HandleReturnType()
        {
            var argument = _env.MethodDecl.CSSignature.First();

            // @_cdecl property wrapper: String returns via Utf8Slice (C struct), not SwiftString.
            // The Swift @_cdecl wrapper returns SBW_Utf8Slice; C# receives it as Utf8Slice.
            // No MarshalFromSwift needed — PropertyHandler's getter body handles the conversion.
            // A carved-out scalar LocalizedStringResource getter rides the same Utf8Slice wire.
            if (_env.MethodDecl.UsesCdeclPropertyWrapper &&
                argument.SwiftTypeSpec is NamedTypeSpec cdeclStrNts &&
                (cdeclStrNts.Name == "Swift.String" || MarshallingHelpers.IsLocalizedStringResource(cdeclStrNts)))
            {
                SetReturnType("Utf8Slice");
                return;
            }

            // Decomposed Optional getter: return the inner type as nullable (T?) directly.
            // The Swift wrapper passes (rawPayload, hasValue) separately; C# reads the inner value
            // and constructs T? without going through SwiftOptional<T> / VWT operations.
            if (_env.MethodDecl.UsesCdeclPropertyWrapper &&
                !_env.MethodDecl.IsSubscriptAccessor &&
                !ExistentialHandler.IsOptionalAnyErrorSpec(argument.SwiftTypeSpec) &&
                OptionalMarshalClassifier.IsDecomposed(argument.SwiftTypeSpec, _env.TypeDatabase))
            {
                var projection = _factory.Project(argument.SwiftTypeSpec,
                    _env.NewProjectionContext(isParameter: false, genericContext: _genericContext,
                        parentTypeDecl: _env.ParentDecl as TypeDecl));
                if (projection is OptionalProjection optProj)
                {
                    // Existential inner: use the public type (IProtocol?) not the container (ExistentialContainer1?)
                    // because the method body wraps the container in a proxy before returning.
                    if (optProj.InnerProjection is ExistentialProjection)
                    {
                        SetReturnType($"{optProj.InnerProjection.PublicType}?");
                        return;
                    }
                    // Use the inner type's MarshalFromSwift type as nullable
                    SetReturnType($"{optProj.InnerProjection.MarshalFromSwiftType}?");
                    return;
                }
            }

            // Top-level non-optional existential return: a PAT-with-conformers existential projects to
            // Swift.Runtime.ExistentialUnion (the read-only forward try-cast wrapper). This is resolved
            // directly off the env-path oracle — the SAME call the return-body wrapping in
            // WrapperEmitter.Return makes — so signature and body agree. It is kept OUT of the factory on
            // purpose: ProjectOptional forces IsParameter=false on an Optional's inner, so a factory gate
            // on !IsParameter would wrongly flip optional existential PARAMETERS (and collection elements)
            // to an unmarshallable union. Only the union case is intercepted here; every other existential
            // (proxy interface, well-known, object fallback) falls through to the factory unchanged. The
            // engine reaches the env handler via MethodEnvironment.EmissionContext; when it is absent
            // (no conformers / engine unwired) the oracle returns the old type and this is a no-op.
            // Position eligibility (subscript/async deferral) is centralized in
            // MethodEnvironment.AllowsExistentialReturnUnionProjection so the signature path, the
            // return-body wrapping in WrapperEmitter.Return, and the degradation-marker suppression in
            // MethodHandler all consult ONE answer and cannot desync. When the position is ineligible (or
            // the existential has no known conformers / the engine is unwired, e.g. a settable property's
            // accessor env) the oracle returns the old type and this is a no-op — the existential falls
            // through to the factory unchanged.
            if (_env.ExistentialHandler.IsExistential(argument.SwiftTypeSpec))
            {
                var existentialReturnList = _env.ExistentialHandler.ToProtocolListTypeSpec(argument.SwiftTypeSpec)!;
                var existentialReturnType = _env.ExistentialHandler.GetPublicExistentialType(
                    existentialReturnList, allowUnionProjection: _env.AllowsExistentialReturnUnionProjection);
                if (existentialReturnType == "Swift.Runtime.ExistentialUnion")
                {
                    SetReturnType(existentialReturnType);
                    return;
                }
            }

            // Try factory-based projection for non-tuple types.
            // Tuples use legacy handling to preserve element labels and match marshalling
            // (factory TupleProjection does deep conversion; marshalling hasn't been updated yet).
            // Property accessors skip the result for convertible/native-remapped types
            // (String→string, Array→IReadOnlyList, etc.) to maintain raw-type consistency.
            if (argument.SwiftTypeSpec is not TupleTypeSpec)
            {
                var projection = _factory.Project(argument.SwiftTypeSpec,
                    _env.NewProjectionContext(isParameter: false, genericContext: _genericContext,
                        parentTypeDecl: _env.ParentDecl as TypeDecl));
                // Class-bound existential array accessor (bare [any P] or Optional [any P]?): keep the raw
                // SwiftArray<T> (or SwiftOptional<SwiftArray<T>>) carrier — ShouldSkipProjectionForAccessor
                // is true for arrays — but source it from the projection's ContainerTypeName (the 16-byte
                // ClassExistentialContainer1 stride the Swift array is laid out with) rather than the legacy
                // bound-generic translation below, which yields the 40-byte opaque ExistentialContainer1. The
                // getter body returns on the 16-byte carrier, so an accessor return type on the opaque carrier
                // mismatches it (CS0029 on the getter helper). See ClassBoundExistentialArrayAccessorCarrier.
                var accessorReturnCarrier = ClassBoundExistentialArrayAccessorCarrier(projection);
                if (accessorReturnCarrier != null)
                {
                    SetReturnType(accessorReturnCarrier);
                    return;
                }
                if (projection != null && !ShouldSkipProjectionForAccessor(argument.SwiftTypeSpec))
                {
                    // Guard: unsupported closure returns must use AnyType to match P/Invoke.
                    // The factory can project closures with existential args (any P → object)
                    // but the P/Invoke falls back to AnyType when IsSupportedClosure is false.
                    // Check both direct ClosureTypeSpec and Optional<Closure> (P/Invoke uses
                    // IsClosure() which unwraps Optional, so we must match that behavior).
                    if (_env.ClosureHandler.IsClosure(argument) &&
                        !_env.ClosureHandler.IsSupportedClosure(_env.ClosureHandler.GetClosureTypeSpec(argument)!))
                    {
                        // Fall through to legacy path which produces AnyType
                    }
                    else
                    {
                        SetReturnType(projection.PublicType);
                        return;
                    }
                }
            }

            // Fallback: tuple return types (preserves element labels and shallow conversion)
            if (_env.TupleHandler.IsTuple(argument.SwiftTypeSpec))
            {
                var tupleTypeSpec = (TupleTypeSpec)argument.SwiftTypeSpec;
                bool hasGenericElements = _env.TupleHandler.HasGenericTypeParameterElements(tupleTypeSpec);
                if (_env.TupleHandler.IsSupportedTuple(tupleTypeSpec) ||
                    _env.TupleHandler.IsSupportedTuple(tupleTypeSpec, _genericContext))
                    SetReturnType(_env.TupleHandler.GetCSharpTupleType(tupleTypeSpec, typeSpec =>
                    {
                        // Try factory projection first for bound generics (Optional, Array, Dictionary)
                        var projection = _factory.Project(typeSpec,
                            _env.NewProjectionContext(isParameter: false, genericContext: _genericContext,
                                parentTypeDecl: _env.ParentDecl as TypeDecl));
                        if (projection != null)
                            return projection.PublicType;

                        if (MarshallingHelpers.IsSwiftString(typeSpec))
                            return "string";
                        return TranslateTypeSpecForConversion(typeSpec);
                    }));
                else
                    SetReturnType(TypeDatabaseExtensions.AnyType.CSharpTypeName.FullyQualifiedName);
                return;
            }

            // Optional<reference-type> accessor: reference optionals use nullable pointer ABI (IntPtr where nil = 0).
            // Covers ObjC-bridged (NSString, etc.), ObjC-rooted (NSObject subclasses), and pure Swift classes.
            // The accessor helper returns raw IntPtr, PropertyHandler applies the appropriate conversion
            // (GetNSObject for ObjC types, MarshalFromSwift for pure Swift classes).
            if (_env.MethodDecl.IsAccessor && CdeclParamMapper.IsOptionalWithReferenceInner(argument.SwiftTypeSpec, _env.TypeDatabase))
            {
                SetReturnType("IntPtr");
                return;
            }

            // ObjC-bridgeable container accessor (e.g., [URL], [String: URL], Set<URL>):
            // The P/Invoke returns IntPtr (ObjC collection handle via ClassPointer ABI).
            // The accessor helper returns raw IntPtr, PropertyHandler applies NSArray/NSDictionary/NSSet conversion.
            if (_env.MethodDecl.IsAccessor &&
                (CdeclParamMapper.IsObjCBridgeableContainer(argument.SwiftTypeSpec, _env.TypeDatabase) ||
                 CdeclParamMapper.IsOptionalObjCBridgeableContainer(argument.SwiftTypeSpec, _env.TypeDatabase)))
            {
                SetReturnType("IntPtr");
                return;
            }

            // Fallback: bound generic return types that the factory couldn't project.
            // Covers two cases:
            //   1. Accessors: factory skipped by ShouldSkipProjectionForAccessor to preserve raw ABI types
            //   2. Non-accessors: factory returns null when inner type is unsupported (e.g., frozen-with-memory
            //      structs like AsyncResult cause Optional<AsyncResult> to fail projection)
            // TranslateBoundGenericTypeToCSharp produces the correct raw name with generic args
            // (e.g., SwiftOptional<SwiftArray<int>>). These types must stay raw because the marshalling
            // body (WrapperEmitter) generates .Payload access that requires SwiftOptional<T>, not T?.
            if (_env.BoundGenericsHandler.IsBoundGeneric(argument))
            {
                SetReturnType(_env.BoundGenericsHandler.TranslateBoundGenericTypeToCSharp(argument, _genericContext));
                return;
            }

            // Fallback: generic type parameters (T, U)
            if (argument.IsGeneric)
            {
                var csTypeParamName = _env.GenericTypeMapping[argument.SwiftTypeSpec.ToString()].TypeParameter;
                SetReturnType(csTypeParamName);
                return;
            }

            // Fallback: type record (Protocol kind → AnyType, frozen-with-memory-management, etc.)
            var typeRecord = _env.TypeDatabase.GetTypeRecordOrAnyType(argument.SwiftTypeSpec);
            if (typeRecord.Kind == TypeRecordKind.Protocol)
            {
                SetReturnType(TypeDatabaseExtensions.AnyType.CSharpTypeName.FullyQualifiedName);
                return;
            }

            // Guard: if resolved name is bare generic (e.g., "SwiftOptional" from
            // Optional<UnsupportedClosure>), use AnyType to prevent CS0305.
            var resolvedReturnName = typeRecord.CSharpTypeName.FullyQualifiedName;
            if (TypeDatabaseExtensions.IsBareGenericTypeName(resolvedReturnName))
            {
                SetReturnType(TypeDatabaseExtensions.AnyType.CSharpTypeName.FullyQualifiedName);
                return;
            }
            SetReturnType(resolvedReturnName);
        }

        /// <summary>
        /// Handles the arguments of the method.
        /// Uses GetCSharpParameterName() for public API parameter names.
        /// </summary>
        public void HandleArguments()
        {
            // Pre-compute deduplicated parameter names so all consumers see consistent names
            NameProvider.DeduplicateParameterNames(_env.MethodDecl.CSSignature);

            foreach (var argument in _env.MethodDecl.CSSignature.Skip(1))
            {
                // Strip Swift compiler-injected debug params (#file, #line, #column, #function)
                if (DefaultParameterOverloadEmitter.IsDebugParameter(argument))
                    continue;

                // Skip empty tuple () parameters — Swift's Void type is zero-sized and carries no value.
                // Common in ExpressibleByNilLiteral conformances: init(nilLiteral: ()).
                if (argument.SwiftTypeSpec.IsEmptyTuple)
                    continue;

                // `T.Type` for an opened own generic T: the C# type argument carries it.
                if (MethodLevelGenericOpening.IsElidedMetatypeArgument(_env, argument))
                    continue;

                var csParamName = NameProvider.GetCSharpParameterName(argument);

                // @_cdecl property wrapper: String params use UTF-8 pointer + length.
                // nint matches Swift's Int (64-bit on ARM64) to avoid truncation.
                // A carved-out scalar LocalizedStringResource setter takes the same UTF-8 bytes;
                // the Swift wrapper rebuilds the resource via LocalizedStringResource(stringLiteral:).
                if (_env.MethodDecl.UsesCdeclPropertyWrapper &&
                    argument.SwiftTypeSpec is NamedTypeSpec cdeclStrArgNts &&
                    (cdeclStrArgNts.Name == "Swift.String" || MarshallingHelpers.IsLocalizedStringResource(cdeclStrArgNts)))
                {
                    AddParameter("IntPtr", csParamName + "Utf8Ptr");
                    AddParameter("nint", csParamName + "Utf8Len");
                    continue;
                }

                // Swift.UnsafeRawBufferPointer → ReadOnlySpan<byte>;
                // Swift.UnsafeMutableRawBufferPointer → Span<byte> (write-back observed after call).
                // Pinning happens in the method body (WrapperEmitter) so the P/Invoke sees
                // two args (IntPtr + nint).
                if (MarshallingHelpers.IsAnyUnsafeRawBufferPointer(argument.SwiftTypeSpec))
                {
                    var spanType = MarshallingHelpers.IsUnsafeMutableRawBufferPointer(argument.SwiftTypeSpec)
                        ? "Span<byte>"
                        : "ReadOnlySpan<byte>";
                    AddParameter(spanType, csParamName);
                    continue;
                }

                // Decomposed Optional setter: parameter is (IntPtr payload, bool hasValue).
                // The accessor method signature shows the inner type as nullable (T?),
                // matching the property type. P/Invoke decomposes to raw pointer + flag.
                if (_env.MethodDecl.UsesCdeclPropertyWrapper &&
                    !_env.MethodDecl.IsSubscriptAccessor &&
                    OptionalMarshalClassifier.IsDecomposed(argument.SwiftTypeSpec, _env.TypeDatabase))
                {
                    var projection = _factory.Project(argument.SwiftTypeSpec,
                        _env.NewProjectionContext(isParameter: true, genericContext: _genericContext,
                            parentTypeDecl: _env.ParentDecl as TypeDecl));
                    if (projection is OptionalProjection optProj)
                    {
                        AddParameter("IntPtr", "payload");
                        AddParameter("bool", "hasValue");
                        continue;
                    }
                }

                // Try factory-based projection for non-tuple types (same guards as HandleReturnType)
                if (argument.SwiftTypeSpec is not TupleTypeSpec)
                {
                    var projection = _factory.Project(argument.SwiftTypeSpec,
                        _env.NewProjectionContext(isParameter: true, genericContext: _genericContext,
                            parentTypeDecl: _env.ParentDecl as TypeDecl));
                    // Class-bound existential array accessor setter (bare [any P] or Optional [any P]?):
                    // mirror the getter return path (HandleReturnType). Keep the raw carrier — SwiftArray<T>
                    // or SwiftOptional<SwiftArray<T>> — sourced from the projection's ContainerTypeName (the
                    // 16-byte ClassExistentialContainer1 stride) rather than the legacy bound-generic
                    // translation below, which yields the 40-byte opaque ExistentialContainer1. The public
                    // property setter builds the value on the 16-byte carrier to match the getter, so a
                    // setter-method parameter on the opaque carrier mismatches it (CS1503 on the *_Set call).
                    // See ClassBoundExistentialArrayAccessorCarrier.
                    var accessorParamCarrier = ClassBoundExistentialArrayAccessorCarrier(projection);
                    if (accessorParamCarrier != null)
                    {
                        AddParameter(accessorParamCarrier, csParamName);
                        continue;
                    }
                    if (projection != null && !ShouldSkipProjectionForAccessor(argument.SwiftTypeSpec))
                    {
                        // Emit `ref` for ALL inout params, not just generic ones. Every concrete inout
                        // type that survives HasInoutWithAbiMismatch (primitives, blittable frozen structs,
                        // frozen enums, frozen-with-ref-field structs) needs the caller's variable passed by
                        // reference so Swift's mutation is observable on return — the fallback paths below
                        // already do this (`argument.IsInOut ? "ref"`); the factory-projection path must
                        // match. Without it a `ref value` into the P/Invoke writes through to a by-value
                        // local copy and the writeback is lost. The matching readback for blittable frozen
                        // structs is emitted by WrapperEmitter's frozen-struct inout writeback.
                        var projInoutModifier = argument.IsInOut ? "ref" : "";
                        AddParameter(projection.PublicType, csParamName, projInoutModifier);
                        continue;
                    }
                }

                // Fallback: tuple arguments (preserves element labels and shallow conversion)
                // NOTE: Method tuple params are NOT factory-projected because the P/Invoke expects
                // ABI types (e.g., IntPtr for Optional) and there's no per-element conversion in
                // the wrapper body. Enum case tuples ARE projected (see EnumHandler.CaseConstruction.cs).
                if (_env.TupleHandler.IsTuple(argument))
                {
                    var tupleTypeSpec = _env.TupleHandler.GetTupleTypeSpec(argument)!;
                    if (_env.TupleHandler.IsSupportedTuple(tupleTypeSpec) ||
                        _env.TupleHandler.IsSupportedTuple(tupleTypeSpec, _genericContext))
                    {
                        // A supplement-homed element type (e.g. Swift.Foundation.Data) is
                        // about to be surfaced verbatim in the public signature; the factory
                        // bypass above means nothing else records the dependency for it.
                        _env.TupleHandler.RecordAppleSupplementReferences(tupleTypeSpec, "MethodSignature.TupleParameter");
                        AddParameter(_env.TupleHandler.GetCSharpTupleType(tupleTypeSpec, _genericContext), csParamName);
                    }
                    else
                    {
                        AddParameter(TypeDatabaseExtensions.AnyType.CSharpTypeName.FullyQualifiedName, csParamName);
                    }
                    continue;
                }

                // Optional<ObjC> accessor setter: use IntPtr (nullable pointer ABI).
                // PropertyHandler passes `value.Handle` or `IntPtr.Zero`.
                if (_env.MethodDecl.IsAccessor && MarshallingHelpers.IsOptionalObjCBridged(argument.SwiftTypeSpec, _env.TypeDatabase))
                {
                    AddParameter("IntPtr", csParamName);
                    continue;
                }

                // ObjC-bridgeable container accessor setter (e.g., [URL], [String: URL], Set<URL>):
                // PropertyHandler passes the ObjC collection handle as IntPtr.
                if (_env.MethodDecl.IsAccessor &&
                    (CdeclParamMapper.IsObjCBridgeableContainer(argument.SwiftTypeSpec, _env.TypeDatabase) ||
                     CdeclParamMapper.IsOptionalObjCBridgeableContainer(argument.SwiftTypeSpec, _env.TypeDatabase)))
                {
                    AddParameter("IntPtr", csParamName);
                    continue;
                }

                // Fallback: bound generic parameters the factory couldn't project.
                // Same rationale as HandleReturnType — raw types needed for marshalling body.
                if (_env.BoundGenericsHandler.IsBoundGeneric(argument))
                {
                    AddParameter(_env.BoundGenericsHandler.TranslateBoundGenericTypeToCSharp(argument, _genericContext), csParamName);
                    continue;
                }

                // Determine ref modifier for inout parameters
                var inoutModifier = argument.IsInOut ? "ref" : "";

                // Fallback: generic type parameters (T, U)
                if (argument.IsGeneric)
                {
                    var csTypeParamName = _env.GenericTypeMapping[argument.SwiftTypeSpec.ToString()].TypeParameter;
                    AddParameter(csTypeParamName, csParamName, inoutModifier);
                    continue;
                }

                // Fallback: type record (Protocol kind → AnyType, frozen-with-memory-management, etc.)
                var typeRecord = _env.TypeDatabase.GetTypeRecordOrAnyType(argument.SwiftTypeSpec);
                if (typeRecord.Kind == TypeRecordKind.Protocol)
                {
                    AddParameter(TypeDatabaseExtensions.AnyType.CSharpTypeName.FullyQualifiedName, csParamName);
                    continue;
                }

                // Guard: if resolved name is bare generic (e.g., "SwiftOptional" from
                // Optional<UnsupportedClosure>), use AnyType to prevent CS0305.
                var resolvedParamName = typeRecord.CSharpTypeName.FullyQualifiedName;
                if (TypeDatabaseExtensions.IsBareGenericTypeName(resolvedParamName))
                {
                    AddParameter(TypeDatabaseExtensions.AnyType.CSharpTypeName.FullyQualifiedName, csParamName, inoutModifier);
                    continue;
                }
                AddParameter(resolvedParamName, csParamName, inoutModifier);
            }

            // Resolve C# default values from Swift default expressions.
            // Must run after all parameters are added so we can enforce the trailing suffix constraint.
            ResolveDefaultValues();
        }

        /// <summary>
        /// Resolves C# default values from SwiftDefaultExpression on each parameter's ArgumentDecl.
        /// Enforces the maximal trailing suffix constraint: only consecutive trailing parameters
        /// where every HasDefaultArg param has a mappable C# default keep their defaults.
        /// </summary>
        private void ResolveDefaultValues()
        {
            // Skip property accessors — they don't have user-facing parameter defaults
            if (_env.MethodDecl.IsAccessor)
                return;

            var args = _env.MethodDecl.CSSignature.Skip(1)
                .Where(a => !DefaultParameterOverloadEmitter.IsDebugParameter(a) && !a.SwiftTypeSpec.IsEmptyTuple)
                .ToList();

            if (args.Count != _parameters.Count)
                return; // Defensive — counts should match

            // Map each parameter's default. Pass the surrounding method's visible generic-parameter
            // names so the mapper recognises sugared unconstrained-T defaults (e.g. `nil` on
            // `value: Value? = nil`) and emits `default` instead of `null` (CS1750).
            var visibleGenericNames = BaseHandler.CollectVisibleGenericParamNames(_env.MethodDecl);
            var mappedDefaults = new string?[_parameters.Count];
            for (int i = 0; i < args.Count; i++)
            {
                if (args[i].HasDefaultArg && args[i].SwiftDefaultExpression != null)
                {
                    mappedDefaults[i] = SwiftDefaultValueMapper.TryMapToCSharpDefault(
                        args[i].SwiftDefaultExpression!, args[i].SwiftTypeSpec, _env.TypeDatabase,
                        visibleGenericNames);
                }
            }

            // Find maximal trailing suffix: longest run from the end where every
            // HasDefaultArg param also has a mapped C# default.
            int suffixStart = _parameters.Count;
            for (int i = _parameters.Count - 1; i >= 0; i--)
            {
                if (!args[i].HasDefaultArg)
                    break; // Non-default param ends the suffix
                if (mappedDefaults[i] == null)
                    break; // Default param without C# mapping ends the suffix
                suffixStart = i;
            }

            // A same-named sibling whose own optional tail overlaps this one would tie a call that
            // stops inside both (CS0121); the overlapping defaults stay Swift-side only.
            suffixStart = Math.Max(suffixStart, OverloadDefaultFloor.RequiredFloor(_env.MethodDecl, _env.TypeDatabase));
            // An async SB0008 member's defaulted existential leaves the short call to its unmarked trim.
            suffixStart = Math.Max(suffixStart, OverloadDefaultFloor.DegradedTrimFloor(_env.MethodDecl, _env.TypeDatabase, _env.EmissionContext));

            // Apply defaults only within the trailing suffix
            for (int i = suffixStart; i < _parameters.Count; i++)
            {
                if (mappedDefaults[i] != null)
                    _parameters[i] = _parameters[i] with { DefaultValue = mappedDefaults[i] };
            }
        }

        /// <summary>
        /// Returns true when this is a property accessor and the type is one that would
        /// receive an idiomatic conversion (String→string, Array→IReadOnlyList, etc.).
        /// Accessor methods must use raw types for these to maintain consistency with
        /// property declarations where PropertyHandler does the conversion.
        ///
        /// Closures and existentials are excluded — they use the projected delegate/interface
        /// type in both accessor and non-accessor contexts (no raw/idiomatic distinction).
        /// </summary>
        /// <summary>
        /// For an ACCESSOR signature whose Swift type is a class-bound (arity-1) existential array — the
        /// bare <c>[any P]</c> or the Optional-wrapped <c>[any P]?</c> — returns the raw carrier type the
        /// accessor method must use, sourced from the projection's own <c>ContainerTypeName</c>; null for
        /// every other shape (those stay on the legacy path with identical output). For a class-bound
        /// (superclass-/AnyObject-constrained / <c>@objc</c>) existential element that carrier is the
        /// 16-byte ClassExistentialContainer1 stride the Swift array is laid out with, whereas the legacy
        /// bound-generic translation yields the 40-byte opaque ExistentialContainer1. The getter body's
        /// MarshalFromSwift and the public property setter both build on the 16-byte carrier (and for the
        /// Optional shape OptionalProjection composes it as SwiftOptional&lt;SwiftArray&lt;…&gt;&gt; via
        /// the inner array's MarshalFromSwiftType), so the accessor method signature must match it or the
        /// binding fails to compile — CS0029 on the getter return, CS1503 on the setter call. Opaque
        /// existential and ObjC-bridged arrays are unaffected: their element carrier already equals the
        /// legacy carrier.
        /// </summary>
        private string? ClassBoundExistentialArrayAccessorCarrier(ITypeProjection? projection)
        {
            if (!_env.MethodDecl.IsAccessor || projection is null)
                return null;
            if (projection is ArrayProjection { ElementProjection: ExistentialProjection { IsClassBoundArity1: true } } arrayProj)
                return arrayProj.ContainerTypeName;
            if (projection is OptionalProjection { InnerProjection: ArrayProjection { ElementProjection: ExistentialProjection { IsClassBoundArity1: true } } } optionalProj)
                return optionalProj.ContainerTypeName;
            return null;
        }

        private bool ShouldSkipProjectionForAccessor(TypeSpec typeSpec)
        {
            if (!_env.MethodDecl.IsAccessor)
                return false;

            // Closures (including Optional<Closure>) always use projected delegate types
            if (typeSpec is ClosureTypeSpec)
                return false;
            if (_env.ClosureHandler.IsOptionalClosure(typeSpec))
                return false;

            // Existentials (including Optional<any Protocol>) always use projected types
            if (_env.ExistentialHandler.IsExistential(typeSpec))
                return false;
            if (_env.ExistentialHandler.IsOptionalExistential(typeSpec))
                return false;

            // ObjC-bridgeable types (URL, URLRequest) must use projection even for accessors:
            // the P/Invoke returns IntPtr (ObjC pointer), so the accessor method must
            // return the native type (Foundation.NSUrl), not the internal wrapper type.
            if (typeSpec is NamedTypeSpec named &&
                _env.TypeDatabase.TryGetTypeRecord(named, out var tr) &&
                MarshallingHelpers.IsObjCBridgeable(tr))
                return false;

            return MarshallingHelpers.IsConvertibleType(typeSpec) ||
                   _env.TypeConversionHandler.HasNativeTypeRemapping(typeSpec);
        }

        /// <summary>
        /// Translates a TypeSpec to C# type name for use in tuple element translation.
        /// Handles existentials, generic type parameters, and type record lookup.
        /// Kept for tuple handling until marshalling is updated in step 3c.
        /// </summary>
        private string TranslateTypeSpecForConversion(TypeSpec typeSpec)
        {
            // Handle existential types (ProtocolListTypeSpec and NamedTypeSpec with IsAny)
            if (_env.ExistentialHandler.IsExistential(typeSpec))
            {
                var protocolList = _env.ExistentialHandler.ToProtocolListTypeSpec(typeSpec);
                if (protocolList != null && _env.ExistentialHandler.IsSupportedExistential(protocolList))
                {
                    var publicType = _env.ExistentialHandler.GetPublicExistentialType(protocolList);
                    if (publicType == "object")
                    {
                        // Finding 53: the existential collapsed to AnyType — record the loud
                        // SWIFTBIND026 degradation rather than letting the member silently go untyped.
                        ReportCollector.RecordObjectDegradation(protocolList?.ToString() ?? "<unknown>");
                        return TypeDatabaseExtensions.AnyType.CSharpTypeName.FullyQualifiedName;
                    }
                    return publicType;
                }
                return TypeDatabaseExtensions.AnyType.CSharpTypeName.FullyQualifiedName;
            }

            if (typeSpec is NamedTypeSpec namedTypeSpec)
            {
                if (TypeSpecHelpers.IsGenericTypeParameter(namedTypeSpec.Name) &&
                    _genericContext.TryResolve(namedTypeSpec.Name, out var csName))
                {
                    return csName;
                }

                var typeRecord = _env.TypeDatabase.GetTypeRecordOrAnyType(namedTypeSpec);
                if (typeRecord == TypeDatabaseExtensions.AnyType ||
                    typeRecord == TypeDatabaseExtensions.IntPtrType)
                {
                    return typeRecord.CSharpTypeName.FullyQualifiedName;
                }

                // A type nested in a bound generic (`Outer<Int32>.Leaf`): the record above is the
                // leaf's, and the arguments go on the outer segment rather than after the leaf.
                if (BoundGenericTranslation.TryTranslateNestedInBoundGeneric(_env.TypeDatabase, namedTypeSpec,
                        TranslateTypeSpecForConversion, out var nestedTypeName))
                {
                    return nestedTypeName;
                }

                if (namedTypeSpec.GenericParameters.Count > 0)
                {
                    var translatedParams = namedTypeSpec.GenericParameters
                        .Select(p => TranslateTypeSpecForConversion(p))
                        .ToList();
                    return $"{typeRecord.CSharpTypeName.FullyQualifiedName}<{string.Join(", ", translatedParams)}>";
                }

                return typeRecord.CSharpTypeName.FullyQualifiedName;
            }
            return TypeDatabaseExtensions.AnyType.CSharpTypeName.FullyQualifiedName;
        }
    }

    /// <summary>
    /// Provides methods for handling method signatures.
    /// </summary>
    public class SignatureHandler
    {
        private Signature? _pInvokeSignature;
        private Signature? _wrapperSignature;
        private readonly MethodEnvironment _env;

        public SignatureHandler(MethodEnvironment env)
        {
            _env = env;
        }

        /// <summary>
        /// Gets the PInvoke signature.
        /// </summary>
        /// <returns>The PInvoke signature.</returns>
        public Signature GetPInvokeSignature()
        {
            if (_pInvokeSignature == null)
            {
                var pInvokeSignature = new PInvokeSignatureBuilder(_env);
                pInvokeSignature.HandleReturnType();
                pInvokeSignature.HandleSwiftAsync();

                // Parameter ordering is determined by the CdeclSignatureContract —
                // the single source of truth for phase ordering across C# P/Invoke
                // and Swift wrapper emitters.
                var order = CdeclSignatureContract.DetermineParameterOrder(_env);
                foreach (var phase in order.Phases)
                {
                    switch (phase)
                    {
                        case CdeclPhase.ResultPtr:
                            break; // Already handled in HandleReturnType
                        case CdeclPhase.ErrorOut:
                            pInvokeSignature.HandleSwiftError();
                            break;
                        case CdeclPhase.Self:
                            pInvokeSignature.HandleSwiftSelf();
                            break;
                        case CdeclPhase.Arguments:
                            pInvokeSignature.HandleArguments();
                            break;
                        case CdeclPhase.Metadata:
                            pInvokeSignature.HandleGenericMetadata();
                            // Both constructor and method @_cdecl wrappers need PWT for
                            // constrained generic types — the metadata accessor requires PWT
                            // to instantiate the specialized metatype.
                            pInvokeSignature.HandleProtocolConformance();
                            break;
                        case CdeclPhase.OpenRefusal:
                            pInvokeSignature.HandleOpenRefusal();
                            break;
                    }
                }

                // For non-throwing methods and non-cdecl constructors, HandleSwiftError
                // is still needed for the [SwiftError] attribute on the return type.
                // The contract only includes ErrorOut for throwing methods, so call
                // HandleSwiftError unconditionally to handle the attribute annotation
                // (it's a no-op if already called via the ErrorOut phase above).
                if (!order.Phases.Contains(CdeclPhase.ErrorOut))
                {
                    pInvokeSignature.HandleSwiftError();
                }

                // Class members whose native function takes @thick Self.Type as self (allocating
                // initializers, static and class members) carry the class metatype in the self
                // register. It sits outside the cdecl phase contract on purpose: no wrapper lane
                // declares it, and the register — not the argument position — is what the callee
                // reads.
                pInvokeSignature.HandleClassMetatypeSelf();

                _pInvokeSignature = pInvokeSignature.Build();
            }
            return _pInvokeSignature;
        }

        /// <summary>
        /// Gets the wrapper method signature.
        /// </summary>
        /// <returns>The wrapper method signature.</returns>
        public Signature GetWrapperSignature()
        {
            if (_wrapperSignature == null)
            {
                var wrapperSignature = new WrapperSignatureBuilder(_env);
                wrapperSignature.HandleReturnType();
                wrapperSignature.HandleArguments();
                _wrapperSignature = wrapperSignature.Build();
            }
            return _wrapperSignature;
        }
    }
}
