// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

namespace BindingsGeneration;

public enum HelperPwtResolutionMode
{
    StaticInterface,
    Descriptor
}

/// <summary>
/// One protocol-conformance entry on a generic type parameter, pre-flattened
/// at <see cref="PInvokeHelperContext.CreateIfGeneric(TypeDecl, ITypeDatabase)"/>
/// time so the emitter can render the right witness-table call site without
/// re-walking the type database for each declaration.
/// </summary>
public sealed record HelperPwtEntry(
    int GenericParamIndex,
    /// <summary>The C# generic parameter name, e.g. "T0" / "TKey".</summary>
    string GenericParamCsName,
    /// <summary>The simple protocol name (e.g. "AnyInterpolatable", "Hashable").</summary>
    string ProtocolName,
    /// <summary>The fully-qualified protocol name (e.g. "Module.ProtocolName") — used as the lex sort key for witness-table ordering.</summary>
    string ProtocolModuleQualifiedName,
    /// <summary>True when the protocol can be projected as a static C# interface (no associated types or Self requirements and present in the TypeDatabase).</summary>
    bool IsResolvable,
    /// <summary>For resolvable conformances: the C# interface name (e.g. "ISwiftHashable", "IDescribable").</summary>
    string? ResolvableInterfaceName,
    /// <summary>For unresolvable conformances: the protocol descriptor symbol (e.g. "$s{len}{Module}{len}{Protocol}Mp").</summary>
    string? DescriptorSymbol,
    /// <summary>For unresolvable conformances: the dylib path that exports the descriptor.</summary>
    string? LibraryPath)
{
    /// <summary>The zero-based witness position after all parent metadata slots.</summary>
    public int WitnessOrdinal { get; init; }

    /// <summary>How the managed call site obtains this witness table.</summary>
    public HelperPwtResolutionMode ResolutionMode => IsResolvable
        ? HelperPwtResolutionMode.StaticInterface
        : HelperPwtResolutionMode.Descriptor;

    /// <summary>
    /// Whether this witness belongs to the supported direct-register metadata-accessor shape.
    /// Property wrappers deliberately stop when any parent metadata/PWT plan exceeds three slots.
    /// </summary>
    public bool IsRegisterEligible { get; init; }
}

/// <summary>
/// A conformance constraint the ABI described on a generic parameter that could not
/// be lowered into a <see cref="HelperPwtEntry"/>. Carrying the constraint (rather
/// than silently dropping it at flattening time) is what lets
/// <see cref="TypeMetadataAccessorSkipGate"/> refuse to emit the type when the real
/// PWT count is unknown.
/// </summary>
public sealed record UnresolvedPwtConstraint(
    /// <summary>The declaration-order index of the generic parameter the conformance applied to.</summary>
    int GenericParamIndex,
    /// <summary>The C# generic parameter name, e.g. "T0".</summary>
    string GenericParamCsName,
    /// <summary>The simple protocol name (e.g. "MyTrait").</summary>
    string ProtocolName,
    /// <summary>The fully-qualified protocol name (e.g. "MyModule.MyTrait").</summary>
    string ProtocolModuleQualifiedName,
    /// <summary>
    /// Why the constraint could not be lowered — e.g. "unknown protocol in type database"
    /// or "PAT/Self-requirement protocol without descriptor symbol".
    /// </summary>
    string Reason);

/// <summary>
/// Context for collecting P/Invoke declarations that need to be emitted in a helper class.
/// Used for generic types where DllImport cannot appear directly inside the generic class (CS7042).
/// </summary>
public class PInvokeHelperContext
{
    /// <summary>
    /// The name of the helper class that will contain the P/Invoke declarations.
    /// </summary>
    public string HelperClassName { get; }

    /// <summary>
    /// The list of generic type parameter names (T0, T1, etc.) from the containing generic type.
    /// </summary>
    public IReadOnlyList<string> GenericTypeParameters { get; }

    /// <summary>
    /// The collected P/Invoke declarations.
    /// </summary>
    public List<PInvokeDeclaration> Declarations { get; } = new();

    /// <summary>
    /// Raw code blocks to emit before P/Invoke declarations (e.g., [UnmanagedCallersOnly] callbacks
    /// for protocol extension closure bridges that can't be in a generic context).
    /// </summary>
    public List<string> RawCodeBlocks { get; } = new();

    /// <summary>
    /// Pre-flattened protocol witness-table entries for the type's generic parameters,
    /// in the order Swift's metadata accessor expects: all metadata first (declaration
    /// order), then all PWTs grouped by generic param then sorted lexicographically by
    /// protocol module-qualified name.
    /// </summary>
    public IReadOnlyList<HelperPwtEntry> PwtEntries { get; }

    /// <summary>
    /// Conformance constraints that the ABI JSON declared on a generic parameter but
    /// that could not be lowered into a <see cref="HelperPwtEntry"/> — an unknown or
    /// unprojectable protocol, or a PAT/Self-requirement protocol whose descriptor
    /// symbol the parser did not capture. Swift's metadata accessor still expects a
    /// PWT argument for these slots; silently dropping them can push the real argument
    /// count past 3 (flipping the accessor to the indirect-buffer ABI) while the
    /// emitter still uses the thin-mode P/Invoke. Any non-empty value means the PWT
    /// shape is indeterminate and <see cref="TypeMetadataAccessorSkipGate"/> must
    /// fail closed for this type.
    /// </summary>
    public IReadOnlyList<UnresolvedPwtConstraint> UnresolvedPwtConstraints { get; }

    /// <summary>
    /// True when the type's metadata accessor uses the indirect-buffer ABI
    /// (total of metadata + PWT params exceeds 3).
    /// <see cref="AddMetadataAccessorDeclaration"/> consults this to pick between the
    /// thin multi-argument P/Invoke (&lt;= 3) and a buffer-mode pair (private P/Invoke
    /// taking a single <c>IntPtr</c> buffer + a managed wrapper that stackallocs the
    /// buffer using the thin-mode parameter shape so every existing call site keeps
    /// working unchanged).
    /// </summary>
    public bool ExceedsRegisterArgumentThreshold { get; }

    /// <summary>
    /// True when any ABI-required PWT slot could not be lowered, so the overall
    /// metadata-accessor argument count is not known. Type emission must skip rather
    /// than risk undercounting PWT args and picking the wrong ABI variant.
    /// </summary>
    public bool HasIndeterminatePwtShape => UnresolvedPwtConstraints.Count > 0;

    // Tracks (libraryPath, descriptorSymbol) pairs that have already had their cached
    // descriptor + witness-table helpers emitted into <see cref="RawCodeBlocks"/>, so
    // multiple PWT entries that resolve to the same protocol on the same type only
    // produce one descriptor field, one cache, and one accessor method.
    private readonly HashSet<(string libPath, string symbol)> _emittedDynamicHelpers = new();

    /// <summary>
    /// Creates a new P/Invoke helper context for a generic type.
    /// </summary>
    /// <param name="typeName">The name of the containing generic type.</param>
    /// <param name="genericTypeParameters">The generic type parameter names (T0, T1, etc.).</param>
    /// <param name="pwtEntries">Pre-flattened PWT entries (or empty for unconstrained generics).</param>
    /// <param name="exceedsRegisterThreshold">Set when (metadata + PWT) > 3 — handler must skip.</param>
    public PInvokeHelperContext(
        string typeName,
        IReadOnlyList<string> genericTypeParameters,
        IReadOnlyList<HelperPwtEntry>? pwtEntries = null,
        bool exceedsRegisterThreshold = false,
        IReadOnlyList<UnresolvedPwtConstraint>? unresolvedPwtConstraints = null)
    {
        HelperClassName = $"{typeName}_PInvoke";
        GenericTypeParameters = genericTypeParameters;
        ExceedsRegisterArgumentThreshold = exceedsRegisterThreshold;
        PwtEntries = pwtEntries ?? Array.Empty<HelperPwtEntry>();
        UnresolvedPwtConstraints = unresolvedPwtConstraints ?? Array.Empty<UnresolvedPwtConstraint>();
    }

    /// <summary>
    /// Creates a P/Invoke helper context from a type declaration if it's generic.
    /// Returns null for non-generic types. Pre-flattens any per-parameter protocol
    /// conformances so the metadata-accessor emitter can render the right PWT
    /// arguments — see <see cref="HelperPwtEntry"/>.
    /// </summary>
    /// <param name="typeDecl">The type declaration.</param>
    /// <param name="typeDatabase">
    /// The type database, used to look up each constraint protocol's projection
    /// status (resolvable C# interface vs runtime-only descriptor lookup).
    /// </param>
    /// <returns>A new context for generic types, null otherwise.</returns>
    public static PInvokeHelperContext? CreateIfGeneric(TypeDecl typeDecl, ITypeDatabase typeDatabase)
    {
        var abiParams = GetMetadataAccessorGenericParams(typeDecl);
        if (abiParams.Count == 0)
            return null;

        var typeParams = abiParams
            .Select((p, i) => NameProvider.GetCSharpGenericParameterName(p, i))
            .ToList();

        var (entries, exceedsThreshold, unresolved) =
            FlattenConformances(typeDecl, abiParams, typeParams, typeDatabase);

        // Use qualified name (e.g., "Outer_Inner") to avoid helper class name collisions
        // when deferred helpers from different parent types share the same simple name.
        return new PInvokeHelperContext(
            GetQualifiedTypeName(typeDecl),
            typeParams,
            entries,
            exceedsThreshold,
            unresolved);
    }

    /// <summary>
    /// Backwards-compatible overload that does not consult the type database. Used
    /// only by tests and a few callers that don't need conformance pre-flattening.
    /// New call sites must pass the type database so PWT plumbing works.
    /// </summary>
    public static PInvokeHelperContext? CreateIfGeneric(TypeDecl typeDecl)
    {
        var abiParams = GetMetadataAccessorGenericParams(typeDecl);
        if (abiParams.Count == 0)
            return null;

        var typeParams = abiParams
            .Select((p, i) => NameProvider.GetCSharpGenericParameterName(p, i))
            .ToList();

        return new PInvokeHelperContext(GetQualifiedTypeName(typeDecl), typeParams);
    }

    /// <summary>
    /// The generic parameters Swift's metadata accessor (<c>…Ma</c>) takes, in order. A type
    /// nested in a generic outer has its own accessor, and that accessor takes every parameter in
    /// the nested type's generic signature: the enclosing types' arguments first, then the nested
    /// type's own. That is <c>typeDecl.GenericParameters</c> whole, inherited included, and it is
    /// deliberately NOT the own-parameter list the C# class header declares
    /// (<see cref="GenericTypeEmitter.GetTypeDeclOwnGenericParams"/>): for
    /// <c>Outer&lt;Value&gt;.Inner&lt;Element&gt;</c> the accessor is
    /// <c>(request, Value, Element)</c>, and passing only <c>Element</c> leaves the runtime
    /// reading a garbage pointer as the second argument. A nested type that declares no
    /// parameters of its own still needs its own helper for the same reason — falling back to the
    /// outer's helper would call the outer's accessor, and the value-witness table of the wrong
    /// layout. In C# both levels' parameters are in scope inside the nested class, so every name
    /// here resolves at the call site.
    /// </summary>
    internal static IReadOnlyList<GenericArgumentDecl> GetMetadataAccessorGenericParams(TypeDecl typeDecl)
        => typeDecl.IsGeneric ? typeDecl.GenericParameters : Array.Empty<GenericArgumentDecl>();

    /// <summary>
    /// Pre-flattens per-parameter conformances in the order Swift's metadata accessor
    /// expects: walk generic params in declaration order, and for each param walk its
    /// conformances sorted lex by ConformanceTarget.ModuleQualifiedName.
    /// </summary>
    private static (IReadOnlyList<HelperPwtEntry> entries, bool exceedsThreshold,
            IReadOnlyList<UnresolvedPwtConstraint> unresolved)
        FlattenConformances(TypeDecl typeDecl, IReadOnlyList<GenericArgumentDecl> abiParams,
            IReadOnlyList<string> typeParams, ITypeDatabase typeDatabase)
    {
        var entries = new List<HelperPwtEntry>();
        var unresolved = new List<UnresolvedPwtConstraint>();

        for (int i = 0; i < abiParams.Count; i++)
        {
            var gp = abiParams[i];
            var csName = typeParams[i];

            // Sort lexicographically by module-qualified protocol name per the doc.
            var orderedConformances = gp.GenericConformances
                .OrderBy(c => c.ConformanceTarget.ModuleQualifiedName, StringComparer.Ordinal)
                .ToList();

            foreach (var conformance in orderedConformances)
            {
                if (conformance.Kind != ConformanceKind.Protocol)
                    continue;

                var target = conformance.ConformanceTarget;

                // Marker protocols have no runtime witness tables and do NOT add an
                // argument to the metadata accessor. Mirrors the existing
                // ExistentialHandler.IsMarkerProtocol filter and the parser-side filter
                // in SwiftABIParser.cs:1247. Module-qualified so a same-name app or
                // framework protocol is NOT mistaken for a stdlib marker.
                if (IsStdlibMarkerProtocol(target))
                    continue;

                // Conformance must be a known protocol in the type database to be
                // emitted as a witness-table arg. Legacy behaviour was to silently drop
                // the constraint, but that causes a PWT undercount: Swift's metadata
                // accessor still expects the argument, and a drop can flip the accessor
                // past the 3-arg threshold without the emitter noticing — the thin-mode
                // P/Invoke then uses the wrong ABI. We now RECORD the unresolved
                // constraint; the skip gate fails emission closed so the regression
                // surfaces instead of producing a silently broken binding.
                //
                // Class-bound generic constraints (`<T : SomeClass>`) are an exception:
                // per the Swift ABI a class constraint contributes only a TypeMetadata
                // arg (already counted in `typeParams.Count`) and does NOT add a
                // separate witness-table arg. The parser tags every `:` clause as
                // `ConformanceKind.Protocol` because it has no type-database access,
                // so we use the resolved record's `Kind == Class` to recognise the
                // class-constraint case here. No PWT entry, no `unresolved` row, and
                // therefore no IndeterminatePwtShape skip — matching what Swift's
                // metadata accessor actually expects on the stack.
                if (!typeDatabase.TryGetTypeRecord(target, out var record))
                {
                    unresolved.Add(new UnresolvedPwtConstraint(
                        GenericParamIndex: i,
                        GenericParamCsName: csName,
                        ProtocolName: target.Name,
                        ProtocolModuleQualifiedName: target.ModuleQualifiedName,
                        Reason: "protocol not projected in the type database"));
                    continue;
                }
                if (record.Kind == TypeRecordKind.Class)
                {
                    // Class constraint: no witness table, no metadata-accessor arg.
                    // The C# `where T : ClassName` lives on the type/method declaration
                    // (emitted by GenericTypeEmitter / WrapperEmitter.Signature) and
                    // gives consumers compile-time class-bound type safety without
                    // touching the runtime ABI.
                    continue;
                }
                if (record.Kind != TypeRecordKind.Protocol)
                {
                    unresolved.Add(new UnresolvedPwtConstraint(
                        GenericParamIndex: i,
                        GenericParamCsName: csName,
                        ProtocolName: target.Name,
                        ProtocolModuleQualifiedName: target.ModuleQualifiedName,
                        Reason: "protocol not projected in the type database"));
                    continue;
                }

                bool isResolvable = !TypeDatabaseExtensions.ReachesWitnessTableOnlyThroughDescriptor(record);

                string? interfaceName = null;
                string? descriptorSymbol = null;
                string? libraryPath = null;

                if (isResolvable)
                {
                    // Well-known runtime protocols need split handling. Their TypeRecords
                    // remap CSharpTypeName to a runtime struct (e.g. Swift.Error →
                    // Swift.Foundation.AnyError), so the synthetic "I{Target.Name}" form
                    // has no relationship with record.CSharpTypeName.Namespace.
                    //
                    // Stdlib marker protocols (Swift.Sendable/Copyable/Escapable/
                    // SendableMetatype/BitwiseCopyable) are filtered upstream by
                    // IsStdlibMarkerProtocol (module-qualified) and never
                    // reach this branch, so the only members of IsWellKnownRuntimeProtocol
                    // that can show up here are Swift.Error and _Concurrency.Actor.
                    //
                    // The stdlib error protocol: no I-prefixed interface is ever projected for
                    //   it (its record maps to a runtime struct), so there is nothing for a
                    //   static `GetOrThrowAuto<T, IError>()` to bind to — synthesizing the name
                    //   only compiles in the accidental case where the module happens to declare
                    //   its own same-named protocol, and is a CS0246 everywhere else. It does
                    //   have a real protocol descriptor and witness table, so route it through
                    //   the dynamic descriptor-symbol path used for every other constraint that
                    //   can't be expressed as a C# interface.
                    //
                    // Other well-known runtime protocols (e.g. the implicit actor protocol):
                    //   no projected I-prefix counterpart exists AND no usable descriptor, so
                    //   synthesizing an interface name would produce a CS0246. Route to the
                    //   unresolved list so HasIndeterminatePwtShape skip-gates the
                    //   containing type, matching the no-witness-table treatment in
                    //   MethodValidationGates.IsProtocolAvailableForConstraint.
                    if (TypeDatabaseExtensions.IsWellKnownRuntimeProtocol(record))
                    {
                        if (!string.IsNullOrEmpty(record.ProtocolDescriptorSymbol))
                        {
                            isResolvable = false;
                            descriptorSymbol = record.ProtocolDescriptorSymbol;
                            // The descriptor is a stdlib symbol, so it resolves out of the
                            // Swift runtime rather than any module registered in the database.
                            libraryPath = "/usr/lib/swift/libswiftCore.dylib";
                        }
                        else
                        {
                            unresolved.Add(new UnresolvedPwtConstraint(
                                GenericParamIndex: i,
                                GenericParamCsName: csName,
                                ProtocolName: target.Name,
                                ProtocolModuleQualifiedName: target.ModuleQualifiedName,
                                Reason: "metadata-only well-known runtime protocol has no projected interface"));
                            continue;
                        }
                    }
                    else
                    {
                        // Use the resolved record's namespace (umbrella fallback) so an
                        // umbrella-qualified ABI target whose record lives in a dep module
                        // emits the correct cross-module qualification.
                        var emissionModule = !string.IsNullOrEmpty(record.CSharpTypeName.Namespace)
                            ? record.CSharpTypeName.Namespace
                            : target.Module;
                        interfaceName = NameProvider.GetInterfaceName(
                            target.Name,
                            moduleName: emissionModule,
                            currentModuleName: typeDecl.ModuleDecl?.Name ?? "");
                    }
                }
                else
                {
                    // Self-requirement / associated-type protocols need a runtime
                    // descriptor lookup. Without the descriptor symbol we cannot
                    // construct the lookup, so the PWT shape is indeterminate —
                    // record the constraint and let the skip gate handle it.
                    if (string.IsNullOrEmpty(record.ProtocolDescriptorSymbol))
                    {
                        unresolved.Add(new UnresolvedPwtConstraint(
                            GenericParamIndex: i,
                            GenericParamCsName: csName,
                            ProtocolName: target.Name,
                            ProtocolModuleQualifiedName: target.ModuleQualifiedName,
                            Reason: "PAT/Self-requirement protocol missing descriptor symbol"));
                        continue;
                    }
                    descriptorSymbol = record.ProtocolDescriptorSymbol;
                    libraryPath = typeDatabase.GetLibraryPath(target.Module);
                }

                entries.Add(new HelperPwtEntry(
                    GenericParamIndex: i,
                    GenericParamCsName: csName,
                    ProtocolName: target.Name,
                    ProtocolModuleQualifiedName: target.ModuleQualifiedName,
                    IsResolvable: isResolvable,
                    ResolvableInterfaceName: interfaceName,
                    DescriptorSymbol: descriptorSymbol,
                    LibraryPath: libraryPath));
            }
        }

        // When (num_metadata + num_pwts) > 3, the metadata
        // accessor signature switches to the indirect-buffer ABI (the symbol takes
        // a single const void * const * buffer of arg pointers instead of separate
        // register args). AddMetadataAccessorDeclaration routes to the buffer-mode
        // pair in that case. We count unresolved constraints toward the threshold —
        // the skip gate will refuse the type anyway, but the threshold must reflect
        // Swift's real argument count, not the emitter's reduced view.
        bool exceedsThreshold = (typeParams.Count + entries.Count + unresolved.Count) > 3;

        // Freeze the ABI-facing witness ordinals and register eligibility once, at the same
        // point that resolves parameter and conformance identity. Consumers must not reclassify
        // descriptor versus interface slots independently.
        entries = entries.Select((entry, ordinal) => entry with
        {
            WitnessOrdinal = ordinal,
            IsRegisterEligible = !exceedsThreshold
        }).ToList();

        return (entries, exceedsThreshold, unresolved);
    }

    /// <summary>
    /// Stdlib marker protocols (<c>Swift.Sendable</c>, <c>Swift.Copyable</c>,
    /// <c>Swift.Escapable</c>, <c>Swift.SendableMetatype</c>,
    /// <c>Swift.BitwiseCopyable</c>) have no runtime witness table — the Swift
    /// compiler does not pass them as PWT args to the type metadata accessor.
    /// Module-qualified to avoid misidentifying a same-name app/framework protocol
    /// as a marker. Aligned with <c>ExistentialHandler.IsMarkerProtocol</c> and the
    /// parser-side filter in <c>SwiftABIParser</c>.
    /// </summary>
    private static bool IsStdlibMarkerProtocol(SwiftTypeName protocolTypeName) =>
        protocolTypeName.Module == "Swift" &&
        protocolTypeName.Name is "Sendable" or "Escapable" or "Copyable"
                              or "SendableMetatype" or "BitwiseCopyable";

    /// <summary>
    /// Builds a qualified type name by walking the parent type chain.
    /// For nested types, produces "Parent_Child" to ensure unique helper class names
    /// when multiple nested types with the same simple name exist under different parents.
    /// </summary>
    private static string GetQualifiedTypeName(TypeDecl typeDecl)
    {
        var parts = new List<string>();
        BaseDecl? current = typeDecl;
        while (current is TypeDecl td)
        {
            parts.Add(NameProvider.ToPascalCaseForTypeName(td.Name));
            current = td.ParentDecl;
        }

        if (parts.Count <= 1)
            return NameProvider.ToPascalCaseForTypeName(typeDecl.Name);

        parts.Reverse();
        return string.Join("_", parts);
    }

    /// <summary>
    /// Adds a P/Invoke declaration to the context.
    /// </summary>
    /// <param name="declaration">The P/Invoke declaration to add.</param>
    public void AddDeclaration(PInvokeDeclaration declaration)
    {
        // Deduplicate by method name to avoid duplicate P/Invoke declarations
        // (e.g., multiple failable inits in the same type share PInvokesForSwiftOptional_MetadataAccessor)
        if (Declarations.Any(d => d.MethodName == declaration.MethodName))
            return;
        Declarations.Add(declaration);
    }

    /// <summary>
    /// Gets the additional metadata parameters needed for P/Invoke declarations in a generic type.
    /// Uses IntPtr instead of TypeMetadata to avoid Mono JIT crashes when combined with
    /// SwiftSelf in CallConvSwift P/Invokes (jit-info.c:918 assertion). TypeMetadata is a
    /// single-field struct wrapping IntPtr, so IntPtr is ABI-compatible.
    /// </summary>
    /// <returns>A list of parameter strings like "IntPtr t0Metadata".</returns>
    public IReadOnlyList<string> GetMetadataParameterDeclarations()
    {
        return GenericTypeParameters
            .Select(t => $"IntPtr {t.ToLowerInvariant()}Metadata")
            .ToList();
    }

    /// <summary>
    /// Gets the argument list for passing type metadata to the helper class methods.
    /// Passes TypeMetadata.Handle (IntPtr) to match the IntPtr parameter type.
    /// Uses the unconstrained <see cref="TypeMetadata.GetTypeMetadataOrThrow{T}"/> rather
    /// than <c>SwiftObjectHelper&lt;T&gt;.GetTypeMetadata()</c> so the generator can relax
    /// <c>where T : ISwiftObject</c> on generic params with no protocol constraints
    /// (blittable instantiations like <c>MeshBuffer&lt;Vector3&gt;</c>) without breaking
    /// PWT-helper dispatch. Same caching semantics — both paths populate
    /// <c>TypeMetadata.Cache</c> keyed by <c>typeof(T)</c>.
    /// </summary>
    /// <returns>A list of argument strings like "TypeMetadata.GetTypeMetadataOrThrow&lt;T0&gt;().Handle".</returns>
    public IReadOnlyList<string> GetMetadataArgumentList()
    {
        return GenericTypeParameters
            .Select(t => $"TypeMetadata.GetTypeMetadataOrThrow<{t}>().Handle")
            .ToList();
    }

    /// <summary>
    /// Returns a per-entry suffix that disambiguates same-named protocols from
    /// different modules within this type's PWT list. Empty when the entry's
    /// <see cref="HelperPwtEntry.ProtocolName"/> is unique among <see cref="PwtEntries"/>;
    /// otherwise an <c>_{8-char-hash}</c> derived from the module-qualified name. The
    /// hash makes <c>A.Syncable</c> and <c>B.Syncable</c> emit distinct identifiers
    /// (parameter names, helper field/method names, descriptor caches) so the
    /// generated C# compiles. The simple-name-only spelling is preserved for the
    /// common case (no collision) so existing baselines and snapshots are stable.
    /// </summary>
    private string GetProtocolNameDiscriminator(HelperPwtEntry entry) => ProtocolNameDiscriminator(PwtEntries, entry);

    /// <summary>
    /// The discriminator of <see cref="GetProtocolNameDiscriminator"/> over <paramref name="entries"/>.
    /// Names collide when they share a spelling once the first letter is lowered, the spelling the
    /// descriptor and cache fields use: Swift tells <c>Probe</c> and <c>probe</c> apart, and both would
    /// otherwise declare <c>_probeDescriptor</c>.
    /// </summary>
    internal static string ProtocolNameDiscriminator(IEnumerable<HelperPwtEntry> entries, HelperPwtEntry entry)
    {
        var camel = LowerFirst(entry.ProtocolName);
        int sameNameCount = 0;
        foreach (var other in entries)
        {
            if (string.Equals(LowerFirst(other.ProtocolName), camel, StringComparison.Ordinal))
                sameNameCount++;
            if (sameNameCount > 1) break;
        }
        if (sameNameCount <= 1)
            return string.Empty;

        return "_" + EmitterUtility.DeterministicHash8(entry.ProtocolModuleQualifiedName);
    }

    /// <summary>A protocol name with its first letter lowered, as the helper's field names spell it.</summary>
    internal static string LowerFirst(string name) =>
        string.IsNullOrEmpty(name) ? name : char.ToLowerInvariant(name[0]) + name.Substring(1);

    /// <summary>
    /// Returns the parameter declarations for the **type metadata accessor** P/Invoke
    /// — metadata args for every generic parameter (declaration order) followed by one
    /// PWT arg per resolvable protocol conformance, sorted lex by module-qualified
    /// protocol name within each generic param. All params are <c>IntPtr</c> to avoid the Mono CallConvSwift JIT crash
    /// (jit-info.c:918) and to keep one shared signature shape.
    /// </summary>
    public IReadOnlyList<string> GetTypeMetadataAccessorParameterDeclarations()
    {
        var parameters = new List<string>();

        foreach (var t in GenericTypeParameters)
            parameters.Add($"IntPtr {t.ToLowerInvariant()}Metadata");

        foreach (var entry in PwtEntries)
        {
            var discriminator = GetProtocolNameDiscriminator(entry);
            var pwtName = $"{entry.GenericParamCsName.ToLowerInvariant()}{entry.ProtocolName}{discriminator}PWT";
            parameters.Add($"IntPtr {pwtName}");
        }

        return parameters;
    }

    /// <summary>
    /// Returns the argument list for the **type metadata accessor** P/Invoke call site,
    /// in the order matching <see cref="GetTypeMetadataAccessorParameterDeclarations"/>.
    /// The per-type-parameter metadata expression uses the unconstrained
    /// <see cref="TypeMetadata.GetTypeMetadataOrThrow{T}"/> rather than
    /// <c>SwiftObjectHelper&lt;T&gt;.GetTypeMetadata()</c> — the latter requires
    /// <c>T : ISwiftObject</c> and would not compile when the generator relaxes the
    /// constraint for a parameter with no protocol conformances (so blittable
    /// instantiations like <c>MeshBuffer&lt;Vector3&gt;</c> compile). The unconstrained
    /// helper resolves both ISwiftObject types (via reflection / static-virtual fallback)
    /// and registered foreign value types (CoreGraphics, SIMD, Foundation UUID/Decimal).
    /// For each PWT entry the expression is one of:
    /// <list type="bullet">
    /// <item>Resolvable: <c>ProtocolWitnessTable.GetOrThrowAuto&lt;T0, IDescribable&gt;().Handle</c></item>
    /// <item>Unresolvable (descriptor-symbol): <c>{HelperClassName}.Get{Protocol}PWT(TypeMetadata.GetTypeMetadataOrThrow&lt;T0&gt;()).Handle</c></item>
    /// </list>
    /// The resolvable branch uses <c>GetOrThrowAuto&lt;T, IFoo&gt;()</c>, which requires
    /// <c>T : ISwiftObject</c>; it only fires when a C# interface constraint survives, which
    /// always pairs with the retained <c>ISwiftObject</c> seed in the where clause. The
    /// unresolvable branch sources <c>TypeMetadata</c> through the UNCONSTRAINED
    /// <c>TypeMetadata.GetTypeMetadataOrThrow&lt;T&gt;()</c> helper so it compiles even when
    /// the surrounding where clause has DROPPED the seed — a generic param can survive in
    /// <see cref="PwtEntries"/> via a descriptor-symbol path while its only protocol
    /// conformance is filtered out of the where clause for being a PAT / Self-requirement /
    /// associated-type protocol (e.g. <c>IntentParameter&lt;nint&gt;</c> against the
    /// synthesized <c>_IntentValue</c>), or a descriptor-carrying well-known-runtime protocol
    /// (e.g. an error enum against a <c>Failure : Swift.Error</c> param). See
    /// <c>GenericTypeEmitter.GetWhereClause</c>'s descriptor-path-safe seed drop.
    /// </summary>
    public IReadOnlyList<string> GetTypeMetadataAccessorArgumentList()
    {
        var args = new List<string>();

        foreach (var t in GenericTypeParameters)
            args.Add($"TypeMetadata.GetTypeMetadataOrThrow<{t}>().Handle");

        foreach (var entry in PwtEntries)
        {
            if (entry.IsResolvable)
            {
                args.Add(
                    $"ProtocolWitnessTable.GetOrThrowAuto<{entry.GenericParamCsName}, {entry.ResolvableInterfaceName}>().Handle");
            }
            else
            {
                EmitDynamicPwtHelperIfNeeded(entry);
                var discriminator = GetProtocolNameDiscriminator(entry);
                var helperMethodName = $"Get{entry.ProtocolName}{discriminator}PWT";
                // Source TypeMetadata via the unconstrained helper. The dynamic PWT
                // helper accepts a plain TypeMetadata value, so any provider works —
                // we avoid SwiftObjectHelper<T> here so the call site compiles even
                // when the surrounding type's where clause has dropped the
                // ISwiftObject seed (a generic param can survive in PwtEntries via a
                // descriptor-symbol path while its only protocol conformance is
                // filtered out of the where clause for being a Self requirement
                // / associated-type protocol).
                args.Add(
                    $"{HelperClassName}.{helperMethodName}(TypeMetadata.GetTypeMetadataOrThrow<{entry.GenericParamCsName}>()).Handle");
            }
        }

        return args;
    }

    /// <summary>
    /// Adds a <c>PInvoke_getMetadata</c> declaration for this generic type. Emits a
    /// standard thin-mode P/Invoke when <see cref="ExceedsRegisterArgumentThreshold"/>
    /// is false. Otherwise emits a buffer-mode pair — a private
    /// <c>PInvoke_getMetadata_buffer(TypeMetadataRequest, IntPtr)</c> P/Invoke pointing
    /// at the Swift <c>Ma</c> symbol, plus an <c>internal static</c> wrapper with the
    /// thin-mode parameter shape that stackallocs the buffer. Call sites continue to
    /// invoke <c>PInvoke_getMetadata(TypeMetadataRequest.Complete, ...)</c> unchanged.
    /// Safe to call more than once per type — the underlying <see cref="AddDeclaration"/>
    /// dedupes by method name and the raw block is guarded by
    /// <see cref="_metadataAccessorEmitted"/>.
    /// </summary>
    /// <param name="libraryPath">Dylib hosting the Swift <c>Ma</c> symbol.</param>
    /// <param name="metadataAccessorSymbol">Mangled Swift metadata-accessor symbol.</param>
    /// <param name="emissionContext">
    /// The module's emission context, which the declaration records its Swift call facts on.
    /// </param>
    /// <param name="refusal">
    /// The type's metadata refusal (<see cref="MetadataWrapperEmitter.BuildMetadataRefusal"/>). In
    /// buffer mode the internal wrapper holds the native call, so it opens with it; in thin mode the
    /// caller's <c>GetTypeMetadata</c> does.
    /// </param>
    public void AddMetadataAccessorDeclaration(
        string libraryPath, string metadataAccessorSymbol, ModuleEmissionContext? emissionContext = null, string? refusal = null)
    {
        if (!ExceedsRegisterArgumentThreshold)
        {
            AddDeclaration(new PInvokeDeclaration
            {
                LibraryPath = libraryPath,
                EntryPoint = metadataAccessorSymbol,
                MethodName = "PInvoke_getMetadata",
                ReturnType = "TypeMetadata",
                ParametersString = "TypeMetadataRequest request",
                IsAsync = false,
                MetadataParameters = GetTypeMetadataAccessorParameterDeclarations(),
                CallingConvention = PInvokeCallingConvention.Swift,
                EmissionContext = emissionContext
            });
            return;
        }

        if (!_metadataAccessorEmitted.Add(metadataAccessorSymbol))
            return;

        RawCodeBlocks.Add(BuildBufferModeMetadataAccessorBlock(libraryPath, metadataAccessorSymbol, refusal));

        // The buffer-mode block is raw text, not a formatted declaration, so it records its own
        // Swift-convention transition: the accessor symbol, called with the request and the buffer.
        emissionContext?.RecordSwiftTransition(SwiftTransitionRecord.For(
            BufferModeMetadataAccessorMethodName, metadataAccessorSymbol, libraryPath, null, emissionContext));
    }

    /// <summary>The name of the buffer-mode metadata accessor's Swift-convention P/Invoke.</summary>
    internal const string BufferModeMetadataAccessorMethodName = "PInvoke_getMetadata_buffer";

    // Guards against emitting the buffer-mode wrapper + P/Invoke more than once for
    // the same metadata symbol when a handler re-enters AddMetadataAccessorDeclaration
    // (e.g., failable init metadata re-emission).
    private readonly HashSet<string> _metadataAccessorEmitted = new();

    private string BuildBufferModeMetadataAccessorBlock(string libraryPath, string metadataAccessorSymbol, string? refusal)
    {
        var thinParams = GetTypeMetadataAccessorParameterDeclarations();
        int metadataAndPwtArgCount = thinParams.Count;

        // Named IntPtr params for the wrapper (matches the thin-mode shape so callers
        // are oblivious to the ABI switch).
        var wrapperParamList = "TypeMetadataRequest request";
        if (thinParams.Count > 0)
            wrapperParamList += ", " + string.Join(", ", thinParams);

        // Extract each param's variable name (last whitespace-separated token) for
        // buffer store statements. Each thinParams entry is "IntPtr {name}".
        var storeLines = new List<string>(metadataAndPwtArgCount);
        for (int i = 0; i < metadataAndPwtArgCount; i++)
        {
            var decl = thinParams[i];
            var spaceIdx = decl.LastIndexOf(' ');
            var varName = spaceIdx >= 0 ? decl.Substring(spaceIdx + 1) : decl;
            storeLines.Add($"        buffer[{i}] = {varName};");
        }

        var storeBlock = string.Join("\n", storeLines);

        // Swift metadata accessors ($s…Ma) use Swift's calling convention. The arg-count
        // distinction between thin- and buffer-mode is about register pressure on the Swift
        // side, not about ABI selection: the C# side must declare CallConvSwift either way
        // so register layout matches what the Swift compiler emits. Cdecl here happens to
        // produce identical arm64 code for single-int-in / single-IntPtr-out shapes, which
        // is why this previously passed runtime smoke despite the ABI lie; nested-type
        // metadata accessors with multiple metadata args or PWTs go through the same
        // declaration shape and the lie there reads register state under the wrong ABI.
        return $$"""
            [global::System.Runtime.InteropServices.LibraryImport("{{libraryPath}}", EntryPoint = "{{metadataAccessorSymbol}}")]
            {{PInvokeEmitHelper.SwiftCallConvAttribute}}
            private static partial global::Swift.Runtime.TypeMetadata {{BufferModeMetadataAccessorMethodName}}(global::Swift.Runtime.TypeMetadataRequest request, global::System.IntPtr parameters);

            internal static global::Swift.Runtime.TypeMetadata PInvoke_getMetadata({{wrapperParamList}})
            {
                {{refusal ?? ""}}
                global::System.IntPtr* buffer = stackalloc global::System.IntPtr[{{metadataAndPwtArgCount}}];
            {{storeBlock}}
                return {{BufferModeMetadataAccessorMethodName}}(request, (global::System.IntPtr)buffer);
            }
            """;
    }

    /// <summary>
    /// Emits the cached descriptor + witness-table accessor helpers for one
    /// unresolvable conformance into <see cref="RawCodeBlocks"/>, deduplicated by
    /// (library path, descriptor symbol). The helpers live on the helper P/Invoke
    /// class (which is non-generic to satisfy CS7042) and take the type metadata
    /// as an explicit parameter — the call site (which IS inside the generic type)
    /// supplies <c>SwiftObjectHelper&lt;T&gt;.GetTypeMetadata()</c>. Caching is keyed
    /// by metadata handle so a single helper serves all generic instantiations.
    ///
    /// Mirrors the canonical descriptor + witness-table caching pattern in
    /// <c>SwiftResult.cs:521-544</c> — per-call-site <c>LoadFromSymbol</c> would do
    /// dlopen/dlsym/dlclose on every metadata access, which is unacceptable for hot
    /// paths.
    /// </summary>
    private void EmitDynamicPwtHelperIfNeeded(HelperPwtEntry entry)
    {
        if (entry.IsResolvable || entry.DescriptorSymbol == null || entry.LibraryPath == null)
            return;

        var key = (entry.LibraryPath, entry.DescriptorSymbol);
        if (!_emittedDynamicHelpers.Add(key))
            return;

        // When two same-named protocols from different modules appear on the
        // same type (e.g. T: A.Syncable, U: B.Syncable), the simple-name spelling
        // collides. The discriminator is an empty string in the common case
        // (one protocol with that simple name) and an _<8-char-hash> suffix
        // when more than one entry shares the simple name.
        var discriminator = GetProtocolNameDiscriminator(entry);
        var camelProtocol = LowerFirst(entry.ProtocolName);
        var descriptorFieldName = $"_{camelProtocol}{discriminator}Descriptor";
        var cacheFieldName = $"_{camelProtocol}{discriminator}WitnessTableCache";
        var helperMethodName = $"Get{entry.ProtocolName}{discriminator}PWT";

        // Helper method must be `internal` (not `private`) so the call site
        // — which lives in the outer generic type class, NOT in the helper
        // P/Invoke class — can call it. The helper class itself is already
        // internal, so widening from private to internal does not expose it
        // beyond the assembly.
        var block = $$"""
            private static readonly global::System.Lazy<global::Swift.Runtime.ProtocolDescriptor> {{descriptorFieldName}} =
                new global::System.Lazy<global::Swift.Runtime.ProtocolDescriptor>(() =>
                    global::Swift.Runtime.ProtocolDescriptor.LoadFromSymbol(
                        "{{entry.LibraryPath}}",
                        "{{entry.DescriptorSymbol}}"));

            private static readonly global::System.Collections.Concurrent.ConcurrentDictionary<global::System.IntPtr, global::Swift.Runtime.ProtocolWitnessTable> {{cacheFieldName}} =
                new global::System.Collections.Concurrent.ConcurrentDictionary<global::System.IntPtr, global::Swift.Runtime.ProtocolWitnessTable>();

            internal static global::Swift.Runtime.ProtocolWitnessTable {{helperMethodName}}(global::Swift.Runtime.TypeMetadata typeMetadata) =>
                {{cacheFieldName}}.GetOrAdd(typeMetadata.Handle, _ =>
                    global::Swift.Runtime.SwiftConformance.GetWitnessTableOrThrow(typeMetadata, {{descriptorFieldName}}.Value));
            """;

        RawCodeBlocks.Add(block);
    }

    /// <summary>
    /// Emits the helper class with all collected P/Invoke declarations.
    /// </summary>
    /// <param name="csWriter">The C# code writer.</param>
    public void EmitHelperClass(CSharpWriter csWriter)
    {
        if (Declarations.Count == 0 && RawCodeBlocks.Count == 0)
            return;

        csWriter.WriteLine($"internal static unsafe partial class {HelperClassName}");
        csWriter.WriteLine("{");
        csWriter.Indent++;

        // Emit raw code blocks (e.g., [UnmanagedCallersOnly] callbacks for closure bridges)
        foreach (var block in RawCodeBlocks)
        {
            foreach (var line in block.Split('\n'))
            {
                csWriter.WriteLine(line);
            }
            csWriter.WriteLine();
        }

        foreach (var decl in Declarations)
        {
            decl.Emit(csWriter);
            csWriter.WriteLine();
        }

        csWriter.Indent--;
        csWriter.WriteLine("}");
        csWriter.WriteLine();
    }
}

/// <summary>
/// Represents a P/Invoke declaration that will be emitted in a helper class.
/// </summary>
public class PInvokeDeclaration
{
    /// <summary>
    /// The library path for DllImport.
    /// </summary>
    public required string LibraryPath { get; init; }

    /// <summary>
    /// The entry point (mangled Swift symbol name).
    /// </summary>
    public required string EntryPoint { get; init; }

    /// <summary>
    /// The P/Invoke method name.
    /// </summary>
    public required string MethodName { get; init; }

    /// <summary>
    /// The return type of the P/Invoke method.
    /// </summary>
    public required string ReturnType { get; init; }

    /// <summary>
    /// The parameter list string for the P/Invoke method.
    /// </summary>
    public required string ParametersString { get; init; }

    /// <summary>
    /// Whether this P/Invoke is for an async method (always returns void).
    /// </summary>
    public bool IsAsync { get; init; }

    /// <summary>
    /// Additional TypeMetadata parameters for generic type support.
    /// </summary>
    public IReadOnlyList<string>? MetadataParameters { get; init; }

    /// <summary>
    /// The calling convention for this P/Invoke declaration.
    /// Defaults to Cdecl for backward compatibility (most helper P/Invokes target @_cdecl symbols).
    /// Set explicitly when the P/Invoke targets a @_silgen_name wrapper (Swift convention).
    /// </summary>
    public PInvokeCallingConvention CallingConvention { get; init; } = PInvokeCallingConvention.Cdecl;

    /// <summary>
    /// When set, uses <c>private</c> instead of <c>internal</c> visibility.
    /// </summary>
    public bool UsePrivateVisibility { get; init; }

    /// <summary>
    /// Optional handle to the per-module emission context. Forwarded into
    /// <see cref="PInvokeEmissionInfo.EmissionContext"/> so helper-hoisted P/Invokes
    /// route through the same wrapper-symbol contract gate as direct emissions.
    /// </summary>
    public ModuleEmissionContext? EmissionContext { get; init; }

    /// <summary>
    /// When true and <see cref="EmissionContext"/> is non-null, the in-band
    /// wrapper-symbol contract check fires at format time — refusing to emit a
    /// P/Invoke whose entry point matches a wrapper-symbol convention (SBW_ /
    /// SBSW_) but was never registered by wrapper-emit. Mirrors the field of
    /// the same name on <see cref="PInvokeEmissionInfo"/>.
    /// </summary>
    public bool EnforceWrapperContract { get; init; }

    /// <summary>
    /// The declaring artifact this hoisted P/Invoke hangs off, forwarded into
    /// <see cref="PInvokeEmissionInfo.Owner"/> so the typed <see cref="AbiCallPlan"/> a generic-type
    /// member records is attributable to the recovery unit the verify-recover loop withdraws. Null for a
    /// pure infrastructure declaration (e.g. a generic-type metadata accessor) that no single member owns.
    /// </summary>
    public ArtifactId? Owner { get; init; }

    /// <summary>Forwarded into <see cref="PInvokeEmissionInfo.CallFacts"/>.</summary>
    public SwiftCallFacts? CallFacts { get; init; }

    /// <summary>
    /// Emits the P/Invoke declaration.
    /// </summary>
    /// <param name="csWriter">The C# code writer.</param>
    public void Emit(CSharpWriter csWriter)
    {
        PInvokeEmitHelper.EmitDeclaration(csWriter, new PInvokeEmissionInfo
        {
            LibraryPath = LibraryPath,
            EntryPoint = EntryPoint,
            MethodName = MethodName,
            ReturnType = ReturnType,
            ParametersString = ParametersString,
            CallingConvention = CallingConvention,
            Visibility = UsePrivateVisibility ? PInvokeVisibility.Private : PInvokeVisibility.Internal,
            IsAsync = IsAsync,
            MetadataParameters = MetadataParameters,
            EmissionContext = EmissionContext,
            EnforceWrapperContract = EnforceWrapperContract,
            Owner = Owner,
            CallFacts = CallFacts
        });
    }
}
