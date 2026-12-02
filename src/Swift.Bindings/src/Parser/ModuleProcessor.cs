// Copyright (c) Microsoft Corporation.
// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Text;
using Microsoft.Extensions.Logging;
using Swift.Runtime;

namespace BindingsGeneration
{
    /// <summary>
    /// Represents the result of processing a Swift module.
    /// </summary>
    /// <param name="ModuleDatabase">The module database containing type records.</param>
    sealed record ModuleProcessingResult(ModuleTypeDatabase ModuleDatabase);

    /// <summary>
    /// Performs post-processing of types collected from the Swift ABI before generating bindings.
    /// Calculates properties on types which are not directly available from the ABI.
    /// Generates type database entries for structs, enums, and classes.
    /// </summary>
    internal class ModuleProcessor
    {
        private readonly string _module;
        private readonly string _dylibPath;
        private readonly ITypeDatabase _typeDatabase;
        private readonly ModuleTypeDatabase _moduleDatabase;
        private readonly Dictionary<NamedTypeSpec, TypeDecl> _typeDecls;
        private readonly NamespacePatternResolver _namespacePatternResolver;
        private readonly ILogger _logger;
        private readonly HashSet<string> _processingInProgress = new(StringComparer.Ordinal);

        /// <summary>
        /// Whether each processed struct or enum was declared <c>@frozen</c>. Processing overwrites
        /// <see cref="StructDecl.IsFrozen"/> and <see cref="EnumDecl.IsFrozen"/> with the record's
        /// flag, which says whether the value is loadable to clients, so the client-layout walk reads
        /// the declaration from here once it has.
        /// </summary>
        private readonly Dictionary<TypeDecl, bool> _declaredFrozen = new(ReferenceEqualityComparer.Instance);

        private SwiftLayoutResolver? _foreignLayout;

        /// <summary>
        /// Raw Objective-C class names declared in this module's OWN bridging header (the class
        /// records synthesized by <see cref="ObjC.ObjCBridgeRecordFactory"/>). Used to re-anchor a
        /// locally-declared pure-ObjC superclass whose ABI <c>superclassNames</c> segment names an
        /// unrelated imported module. Empty for a Swift-only module.
        /// </summary>
        private readonly IReadOnlySet<string> _localObjCClassNames;

        /// <summary>
        /// Initializes a new instance of the <see cref="ModuleProcessor"/> class.
        /// </summary>
        /// <param name="module">The name of the Swift module being processed.</param>
        /// <param name="dylibPath">The file path to the Swift dynamic library (used for metadata extraction).</param>
        /// <param name="runtimeLibraryName">The library name for DllImport in generated code.</param>
        /// <param name="typeDecls">A dictionary mapping Swift type specs to their declarations.</param>
        /// <param name="typeDatabase">The global type database tracking processed types.</param>
        /// <param name="logger">Logger instance.</param>
        public ModuleProcessor(
            string module,
            string dylibPath,
            string runtimeLibraryName,
            Dictionary<NamedTypeSpec, TypeDecl> typeDecls,
            ITypeDatabase typeDatabase,
            ILogger logger,
            NamespacePatternResolver? namespacePatternResolver = null,
            IReadOnlySet<string>? localObjCClassNames = null)
        {
            _module = module;
            _dylibPath = dylibPath;
            _typeDatabase = typeDatabase;
            // Use runtimeLibraryName for DllImport in generated code
            _moduleDatabase = new ModuleTypeDatabase(module, runtimeLibraryName, logger);
            _typeDecls = typeDecls;
            _namespacePatternResolver = namespacePatternResolver ?? new NamespacePatternResolver();
            _logger = logger;
            _localObjCClassNames = localObjCClassNames ?? System.Collections.Immutable.ImmutableHashSet<string>.Empty;
        }

        /// <summary>
        /// Tries to retrieve a <see cref="TypeRecord"/> for the specified Swift type.
        /// </summary>
        /// <param name="swiftTypeSpec">The Swift type specification.</param>
        /// <param name="record">
        /// When this method returns, contains the <see cref="TypeRecord"/> if found; otherwise, <c>null</c>.
        /// </param>
        /// <returns><c>true</c> if the type was found; otherwise, <c>false</c>.</returns>
        private bool TryGetTypeRecord(NamedTypeSpec swiftTypeSpec, [NotNullWhen(true)] out TypeRecord? record)
        {
            // Bare generic parameters (e.g. τ_0_0 from a frozen generic struct field typed as
            // its own type parameter) are not module-qualified and have no entry in the type
            // database. SwiftTypeName.FromTypeSpec would throw on the single-segment name,
            // so short-circuit to a negative lookup.
            if (!swiftTypeSpec.HasModule())
            {
                record = null;
                return false;
            }

            var swiftTypeName = SwiftTypeName.FromTypeSpec(swiftTypeSpec);

            // First, check if this module is the one being processed. This arm is necessarily
            // local: the in-flight module's records live in _moduleDatabase and are not yet
            // registered into the global TypeDatabase, so they are unreachable through the
            // unified resolver until processing completes.
            if (swiftTypeName.Module == _module)
            {
                return _moduleDatabase.TryGetTypeRecord(swiftTypeName, out record);
            }

            // Otherwise, fall back to the global type database. TypeDatabase.TryGetTypeRecord is
            // itself the unified resolver entry point (the F10 strategy cascade — out-of-module,
            // cross-module alias, Apple supplement, Swift.Error), so cross-module lookups already
            // route through one resolver. Do NOT reintroduce a parallel cascade here.
            return _typeDatabase.TryGetTypeRecord(swiftTypeName, out record);
        }

        /// <summary>
        /// Executes the post-processing workflow for all unprocessed types in the current module.
        /// Produces type database entries for structs, enums, and classes.
        /// </summary>
        /// <returns>A <see cref="ModuleProcessingResult"/>The module database and out-of-module type records.</returns>
        public ModuleProcessingResult FinalizeTypeProcessingAndCreateModuleDatabase()
        {
            foreach (var (typeSpec, typeDecl) in _typeDecls)
            {
                ProcessTypeRecursively(typeSpec, typeDecl);
            }

            ResolveClassHierarchy();
            UpdateObjCRootedTypeRecords();
            DemoteSimpleEnumsUsedAsGenericArgs();

            return new ModuleProcessingResult(_moduleDatabase);
        }

        /// <summary>
        /// Recursively processes a type. If the type is a struct, enum, or class,
        /// calls into specialized handlers.
        /// </summary>
        /// <param name="namedTypeSpec">The Swift type specification.</param>
        /// <param name="typeDecl">The associated type declaration.</param>
        private void ProcessTypeRecursively(NamedTypeSpec namedTypeSpec, TypeDecl typeDecl)
        {
            var swiftTypeName = SwiftTypeName.FromTypeSpec(namedTypeSpec);
            if (_moduleDatabase.IsTypeProcessed(swiftTypeName))
                return;

            if (!_processingInProgress.Add(swiftTypeName.ModuleQualifiedName))
                return; // Cycle detected — already processing this type

            try
            {
                switch (typeDecl)
                {
                    case StructDecl structDecl:
                        ProcessStruct(namedTypeSpec, structDecl);
                        break;

                    case EnumDecl enumDecl:
                        ProcessEnum(namedTypeSpec, enumDecl);
                        break;

                    case ClassDecl classDecl:
                        ProcessClass(namedTypeSpec, classDecl);
                        break;

                    case ProtocolDecl protocolDecl:
                        ProcessProtocol(protocolDecl);
                        break;

                    default:
                        _logger.LogWarning($"Skipping unknown type declaration '{typeDecl.GetType().Name}'.");
                        break;
                }
            }
            finally
            {
                _processingInProgress.Remove(swiftTypeName.ModuleQualifiedName);
            }
        }

        /// <summary>
        /// Processes a Swift struct declaration to determine final properties such as blittability
        /// and frozenness, then registers it into the type database.
        /// </summary>
        /// <param name="namedTypeSpec">The Swift type specification for the struct.</param>
        /// <param name="structDecl">The struct declaration.</param>
        private void ProcessStruct(NamedTypeSpec namedTypeSpec, StructDecl structDecl)
        {
            // A type quarantined at ingestion (malformed ABI record — no mangled name) is withheld from
            // the database entirely, like an @_spi type: not registered, so members and references that
            // reach it fail type resolution and are naturally skipped. We also skip property processing
            // and the metadata-accessor invoke, because its accessor symbol is derived from the very
            // mangled name that is absent — invoking it would read a garbage symbol, and computing its
            // layout could contaminate a retained sibling. Emission tombstones it and its proven
            // dependent closure via the ingestion-withdrawal poison seed.
            if (structDecl.IsIngestionQuarantined)
                return;

            // Another module's struct kept only as the host of this module's nested types: what this
            // module's interface holds of it is a partial declaration, and it has no accessor to read.
            // Its nested types are processed as types of their own.
            if (structDecl.IsUnresolvedForeignHost)
                return;

            // Ensure that all properties are processed or known in the database.
            ProcessStructProperties(structDecl);

            // Get metadata pointer if possible (may fail for cross-platform builds, e.g., iOS on macOS).
            // Skip generic types: their accessors take one IntPtr per generic parameter and
            // DynamicLibraryLoader.invoke calls them with zero args — on a host-arch dylib
            // the accessor reads garbage as type-arg pointers and SIGSEGVs in libswiftCore.
            IntPtr metadataPtr = IntPtr.Zero;
            if (!string.IsNullOrEmpty(structDecl.MetadataAccessor) && !structDecl.IsGeneric)
            {
                try
                {
                    metadataPtr = DynamicLibraryLoader.invoke(_dylibPath, structDecl.MetadataAccessor);
                }
                catch
                {
                    // If metadata accessor fails (e.g., iOS dylib on macOS), continue without metadata
                    _logger.LogWarning($"Failed to get metadata for struct '{structDecl.Name}'. Continuing without metadata.");
                }
            }
            var swiftTypeInfo = new SwiftTypeInfo { MetadataPtr = metadataPtr };

            TypeRecordFlags flags = CacluateFlags(structDecl);

            // Skip @_spi types — they are not part of the public API surface.
            // Not registering them ensures members referencing them fail type resolution
            // and are naturally skipped by the emitter.
            if (!structDecl.IsSpiProtected)
                RegisterStructType(namedTypeSpec, structDecl, swiftTypeInfo, flags);

            // Update the struct declaration in memory so future passes see these properties.
            if (_declaredFrozen.TryAdd(structDecl, structDecl.IsFrozen))
                structDecl.IsDeclaredFrozen = structDecl.IsFrozen;
            structDecl.IsFrozen = (flags & TypeRecordFlags.Frozen) != 0;
        }

        /// <summary>
        /// Ensures that each property in the struct is either from an already processed type
        /// or is recursively processed in this module.
        /// </summary>
        /// <param name="structDecl">The struct declaration.</param>
        /// <exception cref="Exception">
        /// Thrown if a property type cannot be found or processed.
        /// </exception>
        private void ProcessStructProperties(StructDecl structDecl)
        {
            foreach (var propertyDecl in structDecl.Properties)
            {
                // Skip static properties
                if (propertyDecl.IsStatic)
                    continue;

                // Skip existential types - they don't have TypeDecl entries
                // This includes protocol compositions (ProtocolListTypeSpec) and
                // single-protocol existentials (NamedTypeSpec with IsAny=true)
                if (propertyDecl.SwiftTypeSpec is ProtocolListTypeSpec)
                    continue;

                // Every same-module type this property stores INLINE has to have a record before this
                // struct registers, or the container's derived layout and its over-alignment flag are
                // decided purely by which type happened to be declared first in the module. Run ahead
                // of the NamedTypeSpec narrowing below, which would otherwise drop a tuple property
                // whole.
                PreProcessInlineStoredTypes(propertyDecl.SwiftTypeSpec);

                if (propertyDecl.SwiftTypeSpec is not NamedTypeSpec namedPropertyType)
                    continue;

                // Skip existential NamedTypeSpec (any Protocol syntax)
                if (namedPropertyType.IsAny)
                    continue;

                // If the property is from a different module, ensure that type is already processed.
                if (namedPropertyType.Module != _module)
                {
                    if (!_typeDatabase.IsTypeProcessed(namedPropertyType))
                    {
                        _logger.LogWarning(
                                $"Skipping property '{propertyDecl.Name}' of type '{namedPropertyType.NameWithoutModule}' " +
                                $"from module '{namedPropertyType.Module}'. Type should have been processed " +
                                "in a previous module but was not found.");
                        continue;
                    }
                }
                // If the property is in the same module, process it recursively.
                else
                {
                    if (!_typeDecls.TryGetValue(namedPropertyType, out var nestedDecl))
                    {
                        _logger.LogWarning(
                                $"Skipping property '{propertyDecl.Name}' of type '{namedPropertyType.NameWithoutModule}' " +
                                $"from module '{namedPropertyType.Module}'. Not found in type declarations.");
                        continue;
                    }
                    ProcessTypeRecursively(namedPropertyType, nestedDecl);
                }
            }
        }

        /// <summary>
        /// Registers, ahead of the containing struct, every same-module type that
        /// <paramref name="spec"/> stores inline. Recurses through <c>Swift.Optional</c> layers and
        /// tuple elements — both hold their payload inline, and `T?` is spelled
        /// <c>Swift.Optional&lt;T&gt;</c>, so a same-module payload sits behind a foreign outer name
        /// that the property walk would never otherwise follow. Idempotent and cycle-safe:
        /// <see cref="ProcessTypeRecursively"/> returns immediately for an already-processed or
        /// in-progress type.
        /// </summary>
        private void PreProcessInlineStoredTypes(TypeSpec? spec)
        {
            switch (spec)
            {
                case TupleTypeSpec tuple:
                    foreach (var element in tuple.Elements)
                        PreProcessInlineStoredTypes(element);
                    return;

                case NamedTypeSpec named:
                    if (named.Name == "Swift.Optional" && named.GenericParameters.Count == 1)
                    {
                        PreProcessInlineStoredTypes(named.GenericParameters[0]);
                        return;
                    }
                    // The declarations are keyed by one flat module-qualified name with no generic
                    // arguments, so a field spelled `Phantom<Int>` or `Outer.Inner` has to be
                    // normalized to that shape before it can be found — looking the field's own spec
                    // up misses both, and a payload that is never pre-registered puts the container's
                    // frozen flag back at the mercy of declaration order.
                    //
                    // Membership in the declaration map is the whole test, with no comparison against
                    // the current module's name: a type this module writes inside an extension of a
                    // foreign type is spelled under the foreign module yet is declared, and emitted,
                    // right here. Nothing new is registered by admitting it — every entry in that map
                    // is processed under this same key by the top-level walk regardless — so the only
                    // thing this decides is whether a payload is registered before or after the type
                    // that stores it.
                    var payloadKey = DeclLookupKey(named);
                    if (!named.IsAny && _typeDecls.TryGetValue(payloadKey, out var payloadDecl))
                        ProcessTypeRecursively(payloadKey, payloadDecl);
                    return;

                default:
                    return;
            }
        }

        /// <summary>
        /// Computes a struct's record flags. <see cref="TypeRecordFlags.Frozen"/> means loadable to
        /// clients: the struct is marked frozen and nothing it stores inline is address-only to them.
        /// Only stored instance properties count; a computed or static property stores nothing.
        /// </summary>
        /// <param name="structDecl">The struct declaration.</param>
        /// <returns>The struct's record flags.</returns>
        private TypeRecordFlags CacluateFlags(StructDecl structDecl)
        {
            TypeRecordFlags flags = TypeRecordFlags.None;

            // Non-copyable (~Copyable) types list Escapable WITHOUT Copyable.
            // In Swift 6.2+, normal types explicitly list BOTH Copyable and Escapable.
            // In pre-6.2, normal types list neither (both implicit).
            if (structDecl.Conformances.Any(c => c.Protocol.ToString() == "Swift.Escapable") &&
                !structDecl.Conformances.Any(c => c.Protocol.ToString() == "Swift.Copyable"))
                flags |= TypeRecordFlags.NonCopyable;

            if (!structDecl.IsFrozen)
                return flags;

            if (structDecl.IsFrozen)
                flags |= TypeRecordFlags.Frozen;

            var layoutWalk = new HashSet<string>(StringComparer.Ordinal);
            foreach (var propertyDecl in structDecl.Properties)
            {
                // Only stored fields sit in the value, so only they decide whether its layout is
                // fixed to clients and whether Swift passes it in registers. The ABI descriptor
                // marks storage on a `let`, an observed `var`, a `lazy` property's hidden Optional
                // and a property wrapper's backing field, and never on a computed property or a
                // static one, which lives outside the value.
                bool stored = !propertyDecl.IsStatic && propertyDecl.HasStorage;

                // A stored field Swift moves through memory leaves the whole struct moving through
                // memory to its clients, `@frozen` or not. Checked ahead of the NamedTypeSpec
                // narrowing below, which would drop a tuple or composition field whole.
                if (stored && (OwnershipMovesFieldThroughMemory(propertyDecl, bound: null)
                        || StoresClientAddressOnlyValue(propertyDecl.SwiftTypeSpec, bound: null, layoutWalk)))
                    flags &= ~TypeRecordFlags.Frozen;

                // A stored strong reference makes the value one that copying must retain and
                // destroying must release, so the struct needs a managed payload. The record test
                // below sees only a named field whose own record says so; this one also sees a
                // reference held by an AnyObject, a class-bound or Error existential, a closure's
                // context, or a tuple element, none of which has such a record.
                if (stored && StoresStrongReference(propertyDecl.SwiftTypeSpec, depth: 0))
                    flags |= TypeRecordFlags.RequiresMemoryManagement;

                if (propertyDecl.SwiftTypeSpec is not NamedTypeSpec namedPropertyType)
                    continue;

                // For generic frozen structs the inline-carrier decision must follow stored
                // bytes only: a computed Bool/String result does not make the parent
                // reference-bearing. Preserve the established non-generic projection policy for
                // the memory-management and float/bool flags, which only route members more
                // conservatively; changing those existing public shapes is a separate migration.
                if (propertyDecl.IsStatic || (structDecl.IsGeneric && !propertyDecl.HasStorage))
                    continue;

                // The walk above has the last word on a stored field whose layout it can place: a
                // type this module declares, specialized or not, a metatype, or one the layout
                // resolver knows. Only a field it cannot place falls back to the record test below.
                // A generic declaration's record says nothing about one specialization, and a
                // metatype has no record at all, though each is loadable when its layout is.
                bool layoutPlaced = stored && StoredLayoutIsPlaced(namedPropertyType);

                if (!TryGetTypeRecord(namedPropertyType, out var propertyRecord))
                {
                    // Generic types (e.g., Swift.KeyPath<T, V>) may not be registered in the type database.
                    // Treat a stored one as non-frozen, and any one as requiring memory management, to be safe.
                    _logger.LogWarning($"Type not found in the database: {namedPropertyType}. Assuming non-frozen.");
                    if (stored && !layoutPlaced)
                        flags &= ~TypeRecordFlags.Frozen;
                    flags |= TypeRecordFlags.RequiresMemoryManagement;
                    continue;
                }

                // A stored struct field another module's record says is not frozen.
                if (stored && !layoutPlaced
                    && propertyRecord.Kind == TypeRecordKind.Struct && (propertyRecord.Flags & TypeRecordFlags.Frozen) == 0)
                    flags &= ~TypeRecordFlags.Frozen;

                // If any property is heap-allocated, set the RequiresMemoryManagement flag
                if ((propertyRecord.Flags & TypeRecordFlags.RequiresMemoryManagement) != 0 || propertyRecord.Kind == TypeRecordKind.Class)
                    flags |= TypeRecordFlags.RequiresMemoryManagement;

                // Detect float/double and Bool fields for CallConvSwift ABI safety classification.
                // Both are derived from the SAME field classifier that computes the ABI layout
                // string (ClassifyFieldType), so the flag and the layout can never disagree. The
                // classifier is the one place that unwraps Optional: a `Float?`/`Double?`/`CGFloat?`
                // carries a real float in a floating-point register ("f4,i1"/"f8,i1"), which a
                // by-name scalar match on the Optional wrapper would miss — silently passing a
                // float-bearing struct through the SwiftSelf<T> by-value path where the Swift/.NET
                // register assignment diverges. A nested frozen struct whose OWN layout string is
                // null (it carries an unclassifiable field) yields no fragment, so its
                // recursively-accumulated float/bool flag is unioned in as well — a float or bool
                // buried under such a struct is not lost. System structs (CGRect, etc.) resolve
                // through the classifier's own rules and are not flagged here.
                var fieldLayout = ClassifyFieldType(namedPropertyType);
                bool nestedStruct = propertyRecord.Kind == TypeRecordKind.Struct;

                if ((fieldLayout != null && fieldLayout.Contains('f')) ||
                    (nestedStruct && propertyRecord.Flags.HasFlag(TypeRecordFlags.HasFloatFields)))
                    flags |= TypeRecordFlags.HasFloatFields;

                if ((fieldLayout != null && fieldLayout.Contains('b')) ||
                    (nestedStruct && propertyRecord.Flags.HasFlag(TypeRecordFlags.HasBoolFields)))
                    flags |= TypeRecordFlags.HasBoolFields;
            }

            return flags;
        }

        /// <summary>
        /// Whether a value of <paramref name="spec"/>, stored inline, holds a strong reference Swift
        /// retains when it copies the value and releases when it destroys it: a class instance, an
        /// <c>AnyObject</c>, a class-bound or <c>Error</c> existential (one reference, the Error's to
        /// its box), a Swift or block function value (the context, or the block), any of those
        /// inside an Optional or a tuple, a type whose record says it needs memory management, and
        /// <c>Foundation.Data</c>, whose record does not say so though its storage is a reference.
        /// A C or thin function pointer, a metatype and a trivial value hold none. An address-only
        /// value is not answered here: storing one already leaves the struct non-frozen.
        /// <para>
        /// Data's record leaves the flag off because its own C# projection is a value that aliases a
        /// payload some other seam owns (see the runtime's <c>Data.Dispose</c>). A struct storing one
        /// owns that payload, though: projected by value it would be copied by every C# assignment and
        /// released by none of them, so each instance a call hands back would keep its storage alive
        /// for good. Counting the field makes the struct a payload-owning class, whose handle releases
        /// the Data with the rest of the value.
        /// </para>
        /// </summary>
        private bool StoresStrongReference(TypeSpec spec, int depth)
        {
            if (depth > 16)
                return false;
            switch (spec)
            {
                case TupleTypeSpec tuple:
                    return tuple.Elements.Any(element => StoresStrongReference(element, depth + 1));

                case ClosureTypeSpec closure:
                    if (closure.IsConventionC)
                        return false;
                    var convention = closure.HasAttributes
                        ? closure.Attributes.FirstOrDefault(a => a.Name == "convention" && a.Parameters.Count == 1)?.Parameters[0]
                        : null;
                    return convention is not ("c" or "thin");

                case ProtocolListTypeSpec composition:
                    return !composition.IsOpaque && !IsAddressOnlyComposition(composition);

                case NamedTypeSpec named:
                    if (named.Name == "Swift.Optional" && named.GenericParameters.Count == 1 && named.InnerType is null)
                        return StoresStrongReference(named.GenericParameters[0], depth + 1);
                    var name = SwiftLayoutResolver.FullNameOf(named);
                    if (name is "AnyObject" or "Swift.AnyObject" or "Swift.Error" or "Foundation.Data")
                        return true;
                    if (!named.HasModule())
                        return false;
                    if (TryGetOwnDeclaration(named, out var ownDecl))
                    {
                        switch (ownDecl)
                        {
                            case ClassDecl:
                                return true;
                            case ProtocolDecl ownProtocol:
                                return IsClassBound(ownProtocol);
                        }
                    }
                    if (!TryGetTypeRecord(named, out var record))
                        return false;
                    return record.Kind == TypeRecordKind.Class
                        || (record.Flags & TypeRecordFlags.RequiresMemoryManagement) != 0
                        || (record.Kind == TypeRecordKind.Protocol
                            && (record.Flags & (TypeRecordFlags.ClassBound | TypeRecordFlags.ObjCProtocol)) != 0);

                default:
                    return false;
            }
        }

        /// <summary>
        /// True when <paramref name="spec"/>, stored inline in a struct or an enum payload, holds a
        /// value Swift moves through memory, never in registers, between a library and its clients:
        /// a value type whose layout is resilient to them (a non-frozen enum or struct), or an
        /// address-only existential (<c>Any</c>, or <c>any P</c> for a <c>P</c> not bound to classes).
        /// Each counts directly, as an Optional's payload or as a tuple element.
        ///
        /// <para>
        /// Under library evolution a client cannot know a resilient type's size, and an opaque
        /// existential's inline buffer may hold a value only its own witnesses can move, so a struct or
        /// enum storing either is address-only to clients even when it is <c>@frozen</c>: Swift returns
        /// it through the indirect-result register and takes it as an argument by address. One left
        /// frozen here would be returned in registers by a direct call or a tail-call thunk, and Swift
        /// would write the result through whatever the indirect-result register held. A class-bound
        /// existential (a reference and its witness tables), an <c>Error</c> existential (one boxed
        /// reference) and an existential metatype are loadable, and so is a payload an
        /// <c>indirect</c> case keeps in a heap box.
        /// </para>
        ///
        /// <para>
        /// A type this module declares, including one nested in its extension of another module's
        /// type, is answered from its declaration, whatever the processing order and whatever its
        /// record says, since one still being processed has no final record yet. A struct is
        /// address-only when it is not declared <c>@frozen</c> or stores something that is; a frozen
        /// enum when a case stores something that is inline; a generic parameter either stores is as
        /// address-only as the argument bound to it, so an argument it never stores does not count. An
        /// <c>@objc</c> enum is a C enum, stored as its raw value whether or not it is <c>@frozen</c>.
        /// Another module's type, including one this module only extends, is answered by the layout
        /// resolver, which knows the standard library's and the SDK's fixed representations and
        /// otherwise reads the record its own module's processing wrote. A type it cannot place is not
        /// answered here.
        /// </para>
        /// </summary>
        /// <param name="bound">What each generic parameter of the declaration being walked is bound to.</param>
        /// <param name="visiting">The specializations being walked, so a cycle ends.</param>
        private bool StoresClientAddressOnlyValue(TypeSpec? spec, BoundArguments? bound, HashSet<string> visiting)
        {
            switch (spec)
            {
                case TupleTypeSpec tuple:
                    return tuple.Elements.Any(element => StoresClientAddressOnlyValue(element, bound, visiting));

                case ProtocolListTypeSpec composition:
                    // `Any`, `any P & Q`, or an opaque `some P`, whose concrete type the client never sees.
                    return composition.IsOpaque || IsAddressOnlyComposition(composition);

                case NamedTypeSpec named:
                    if (named.Name == "Swift.Optional" && named.GenericParameters.Count == 1 && named.InnerType is null)
                        return StoresClientAddressOnlyValue(named.GenericParameters[0], bound, visiting);
                    if (!named.HasModule())
                        return named.GenericParameters.Count == 0 && named.InnerType is null
                            && bound is not null && bound.AddressOnly.TryGetValue(named.Name, out var boundAddressOnly) && boundAddressOnly;
                    if (TryGetOwnDeclaration(named, out var localDecl))
                    {
                        switch (localDecl)
                        {
                            case EnumDecl localEnum:
                                if (localEnum.IsObjC)
                                    return false;
                                if (!DeclaredFrozen(localEnum, localEnum.IsFrozen))
                                    return true;
                                return DeclarationStoresClientAddressOnlyValue(localEnum, named, bound, visiting);
                            case StructDecl localStruct:
                                if (!DeclaredFrozen(localStruct, localStruct.IsFrozen))
                                    return true;
                                return DeclarationStoresClientAddressOnlyValue(localStruct, named, bound, visiting);
                            case ProtocolDecl localProtocol:
                                // A stored protocol type is its existential, `any` spelled or not.
                                return !IsClassBound(localProtocol);
                            default:
                                return false;
                        }
                    }
                    if (TryGetTypeRecord(named, out var record)
                        && record.Kind == TypeRecordKind.Enum && record.SimpleEnumStorage == SimpleEnumStorage.RawValue)
                        return false;
                    _foreignLayout ??= new SwiftLayoutResolver(Array.Empty<ModuleDecl>(), _typeDatabase);
                    return _foreignLayout.Resolve(named).IsIndirect;

                default:
                    return false;
            }
        }

        /// <summary>
        /// The declaration this module holds for <paramref name="named"/>. A type nested in another, an
        /// extension's receiver included, belongs to the module whose declarations hold it; a top-level
        /// declaration another module names is a receiver this module only extends.
        /// </summary>
        private bool TryGetOwnDeclaration(NamedTypeSpec named, [NotNullWhen(true)] out TypeDecl? decl)
            => _typeDecls.TryGetValue(DeclLookupKey(named), out decl)
               && (decl.ParentDecl is TypeDecl
                   || string.Equals(decl.SwiftTypeName.Module, _module, StringComparison.Ordinal));

        /// <summary>
        /// Whether <see cref="StoresClientAddressOnlyValue"/> places a stored field of this type, as
        /// address-only or as loadable: a type this module declares, a metatype (no storage, the
        /// metadata, or the metadata and witness tables, but never through memory), or a type the
        /// layout resolver lays out.
        /// </summary>
        private bool StoredLayoutIsPlaced(NamedTypeSpec named)
        {
            if (!named.HasModule())
                return false;
            if (TryGetOwnDeclaration(named, out _))
                return true;
            var name = DeclLookupKey(named).Name;
            if ((name.EndsWith(".Type", StringComparison.Ordinal) || name.EndsWith(".Protocol", StringComparison.Ordinal))
                && !_typeDecls.ContainsKey(new NamedTypeSpec(name)) && !TryGetTypeRecord(named, out _))
                return true;
            _foreignLayout ??= new SwiftLayoutResolver(Array.Empty<ModuleDecl>(), _typeDatabase);
            var layout = _foreignLayout.Resolve(named);
            return layout.Layout is not null || layout.IsIndirect;
        }

        /// <summary>
        /// Whether a stored property's reference ownership alone moves the struct through memory.
        /// The runtime tracks a <c>weak</c> reference by its address, so it is never loadable. An
        /// <c>unowned</c> one is loadable only to a native Swift class, or to an existential a native
        /// Swift class constrains; to an Objective-C class, an <c>AnyObject</c> or another class-bound
        /// existential it is tracked the same way as a weak one. An <c>unowned(unsafe)</c> reference is
        /// a plain pointer. A generic parameter stands for the argument <paramref name="bound"/> binds
        /// it to, and is never loadable unbound.
        /// </summary>
        private bool OwnershipMovesFieldThroughMemory(PropertyDecl property, BoundArguments? bound)
        {
            switch (property.ReferenceOwnership)
            {
                case SwiftReferenceOwnership.Weak:
                    return true;
                case SwiftReferenceOwnership.Unowned:
                    var referent = property.SwiftTypeSpec is NamedTypeSpec { Name: "Swift.Optional", GenericParameters.Count: 1 } optional
                        ? optional.GenericParameters[0]
                        : property.SwiftTypeSpec;
                    if (referent is NamedTypeSpec { GenericParameters.Count: 0, InnerType: null } parameter && !parameter.HasModule()
                        && bound is not null && bound.Types.TryGetValue(parameter.Name, out var argument))
                        referent = argument;
                    return referent switch
                    {
                        NamedTypeSpec { IsAny: false } named => !IsNativeSwiftClassType(named),
                        ProtocolListTypeSpec composition => !composition.Protocols.Keys.Any(IsNativeSwiftClassType),
                        _ => true,
                    };
                default:
                    return false;
            }
        }

        /// <summary>Whether <paramref name="named"/> is a native Swift class, this module's or another's.</summary>
        private bool IsNativeSwiftClassType(NamedTypeSpec named)
        {
            if (!named.HasModule())
                return false;
            if (TryGetOwnDeclaration(named, out var decl))
                return decl is ClassDecl referentClass && IsNativeSwiftClass(referentClass);
            return IsNativeSwiftClassRecord(named);
        }

        /// <summary>
        /// Whether a class this module declares is a native Swift class. Read from the declarations,
        /// since the hierarchy pass that marks Objective-C roots runs after the value types are processed.
        /// </summary>
        private bool IsNativeSwiftClass(ClassDecl classDecl) => SwiftClassNativity.IsNative(
            classDecl,
            name => TryGetOwnDeclaration(new NamedTypeSpec(name), out var decl) ? decl : null,
            name => TryGetTypeRecord(new NamedTypeSpec(name), out var record) ? record : null);

        /// <summary>Whether another module's record describes a native Swift class.</summary>
        private bool IsNativeSwiftClassRecord(NamedTypeSpec named)
            => TryGetTypeRecord(named, out var record) && SwiftClassNativity.IsNative(record);

        /// <summary>Whether a struct or enum was declared <c>@frozen</c>, before processing overwrote its flag.</summary>
        private bool DeclaredFrozen(TypeDecl decl, bool current) =>
            _declaredFrozen.TryGetValue(decl, out var declared) ? declared : current;

        /// <summary>
        /// Whether a composition is an opaque existential: none of its members binds it to classes
        /// (<c>AnyObject</c>, a class, or a class-bound protocol). <c>Any</c> has no members. A member
        /// with neither a declaration nor a record, nor a place among the SDK protocols known to bind
        /// to classes, is taken as unbound.
        /// </summary>
        private bool IsAddressOnlyComposition(ProtocolListTypeSpec composition)
        {
            foreach (var member in composition.Protocols.Keys)
            {
                var name = SwiftLayoutResolver.FullNameOf(member);
                if (name is "AnyObject" or "Swift.AnyObject")
                    return false;
                if (_typeDecls.TryGetValue(DeclLookupKey(member), out var memberDecl))
                {
                    if (memberDecl is ProtocolDecl memberProtocol && !IsClassBound(memberProtocol))
                        continue;
                    return false;
                }
                if (AppleFrameworkRegistry.IsKnownClassBoundProtocol(name))
                    return false;
                if (!TryGetTypeRecord(member, out var memberRecord))
                    continue;
                if (memberRecord.Kind != TypeRecordKind.Protocol
                    || (memberRecord.Flags & (TypeRecordFlags.ClassBound | TypeRecordFlags.ObjCProtocol)) != 0)
                    return false;
            }
            return true;
        }

        /// <summary>Whether a protocol this module declares is bound to classes, directly or by refinement.</summary>
        private bool IsClassBound(ProtocolDecl protocol) => SwiftProtocolBounds.IsClassBound(
            protocol,
            name => _typeDecls.TryGetValue(new NamedTypeSpec(name), out var decl) ? decl as ProtocolDecl : null,
            name => TryGetTypeRecord(new NamedTypeSpec(name), out var record) && record.Kind == TypeRecordKind.Protocol
                ? (record.Flags & TypeRecordFlags.ClassBound) != 0
                : null);

        /// <summary>
        /// Whether <paramref name="use"/>, a specialization of a frozen struct or enum this module
        /// declares, stores an address-only value inline: in a struct's stored properties, or in the
        /// payload of an enum case that is not <c>indirect</c>. Each generic parameter is bound to its
        /// argument, the arguments of every segment of <paramref name="use"/> in order, outermost
        /// first, the order of the declaration's own signature; an argument that is itself a parameter
        /// of the declaration being walked stands for what that one is bound to.
        /// </summary>
        private bool DeclarationStoresClientAddressOnlyValue(TypeDecl decl, NamedTypeSpec use,
            BoundArguments? bound, HashSet<string> visiting)
        {
            var arguments = new List<TypeSpec>();
            for (var segment = use; segment is not null; segment = segment.InnerType)
                arguments.AddRange(segment.GenericParameters);
            var parameters = GenericSignatureParser.ParseSignature(decl.RawGenericSig).Parameters;
            BoundArguments? binding = null;
            if (parameters.Count > 0 && parameters.Count == arguments.Count)
            {
                var addressOnly = new Dictionary<string, bool>(StringComparer.Ordinal);
                var types = new Dictionary<string, TypeSpec>(StringComparer.Ordinal);
                for (int i = 0; i < parameters.Count; i++)
                {
                    addressOnly[parameters[i]] = StoresClientAddressOnlyValue(arguments[i], bound, visiting);
                    types[parameters[i]] = arguments[i] is NamedTypeSpec { GenericParameters.Count: 0, InnerType: null } parameter
                                           && !parameter.HasModule() && bound is not null && bound.Types.TryGetValue(parameter.Name, out var outer)
                        ? outer
                        : arguments[i];
                }
                binding = new BoundArguments(addressOnly, types);
            }

            // A specialization already on the walk is being judged by the frame that put it there.
            var key = decl.SwiftTypeName.ModuleQualifiedName
                + (binding is null ? "" : "<" + string.Join(",", parameters.Select(p => binding.Types[p].ToString(true))) + ">");
            if (!visiting.Add(key))
                return false;
            try
            {
                return (decl is StructDecl storedIn && storedIn.Properties.Any(p => !p.IsStatic && p.HasStorage && OwnershipMovesFieldThroughMemory(p, binding)))
                       || InlineStorage(decl).Any(stored => StoresClientAddressOnlyValue(stored, binding, visiting));
            }
            finally
            {
                visiting.Remove(key);
            }
        }

        /// <summary>
        /// What each generic parameter of a declaration being walked is bound to: whether its argument
        /// is address-only stored inline, and the argument itself.
        /// </summary>
        private sealed record BoundArguments(IReadOnlyDictionary<string, bool> AddressOnly, IReadOnlyDictionary<string, TypeSpec> Types);

        /// <summary>
        /// The types a struct or enum stores inline: a struct's stored instance properties, an enum's
        /// payloads outside an <c>indirect</c> case or enum, which keep theirs in a heap box.
        /// </summary>
        private static IEnumerable<TypeSpec> InlineStorage(TypeDecl decl) => decl switch
        {
            StructDecl structDecl => structDecl.Properties
                .Where(p => !p.IsStatic && p.HasStorage)
                .Select(p => p.SwiftTypeSpec),
            EnumDecl { IsIndirect: false } enumDecl => enumDecl.Cases
                .Where(c => !c.IsIndirect)
                .SelectMany(c => c.AssociatedValues),
            _ => Enumerable.Empty<TypeSpec>(),
        };

        /// <summary>
        /// Resolves the C# namespace-owning module for a parsed type. Normally this is the type's
        /// Swift-qualified module. Exception: when the current module declares a nested type inside
        /// a foreign module's type via `extension ForeignModule.ForeignType { struct Nested {} }`,
        /// the nested type is physically emitted in the current module's binding assembly under a
        /// partial-class wrapper of the foreign type. The TypeRecord's CSharpTypeName must point
        /// at the current module's namespace so downstream consumers (enum case payload lookup,
        /// property type resolution) find the actually-emitted C# type. The discriminator is
        /// `ParentDecl is TypeDecl` — top-level cross-module re-exports keep the foreign namespace.
        /// </summary>
        private static string ResolveEmittingModuleName(TypeDecl typeDecl, NamedTypeSpec namedTypeSpec)
        {
            if (typeDecl.ParentDecl is TypeDecl &&
                typeDecl.ModuleDecl != null &&
                !string.IsNullOrEmpty(typeDecl.ModuleDecl.Name) &&
                typeDecl.ModuleDecl.Name != namedTypeSpec.Module)
            {
                return typeDecl.ModuleDecl.Name;
            }
            return namedTypeSpec.Module;
        }

        /// <summary>
        /// The C# identifier path of a type, before PascalCasing: its Swift name below the module. A type
        /// this module declares inside another module's type is emitted under a partial class named
        /// for the declaration that holds it, so its path follows the declarations that hold it; for a
        /// receiver the interface roots at the module (<c>Index</c>, named <c>Swift.String.Index</c>
        /// from its mangling) that is not its Swift name below the module.
        /// </summary>
        private static string RawTypeIdentifier(TypeDecl typeDecl, NamedTypeSpec namedTypeSpec, string emittingModuleName)
        {
            if (emittingModuleName != namedTypeSpec.Module)
            {
                var path = new List<string>();
                for (BaseDecl? decl = typeDecl; decl is TypeDecl held; decl = held.ParentDecl)
                    path.Insert(0, held.SwiftTypeName.Name);
                return string.Join(".", path);
            }
            var name = typeDecl.SwiftTypeName;
            return name.Module == "" ? name.Name : name.ModuleQualifiedName.Substring(name.ModuleQualifiedName.IndexOf(".") + 1);
        }

        /// <summary>
        /// Inserts a struct's details (e.g. name, metadata accessor, frozenness, blittability) into the type database.
        /// </summary>
        /// <param name="namedTypeSpec">The Swift type specification, including module name.</param>
        /// <param name="structDecl">The struct declaration node.</param>
        /// <param name="swiftTypeInfo">Pointer to the Swift metadata plus ValueWitnessTable.</param>
        /// <param name="isFrozen">Indicates whether the struct is effectively frozen.</param>
        private void RegisterStructType(
            NamedTypeSpec namedTypeSpec,
            StructDecl structDecl,
            SwiftTypeInfo swiftTypeInfo,
            TypeRecordFlags flags)
        {
            var emittingModuleName = ResolveEmittingModuleName(structDecl, namedTypeSpec);
            var @namespace = _namespacePatternResolver.ResolveNamespace(emittingModuleName);
            var rawIdentifier = RawTypeIdentifier(structDecl, namedTypeSpec, emittingModuleName);
            var csharpTypeIdentifier = string.Join(".",
                rawIdentifier.Split('.').Select(NameProvider.ToPascalCaseForTypeName));
            // Compute InlineSize from SwiftTypeInfo if metadata is available.
            // This is used by FrozenStructHandler to emit correctly-sized Buffer fields.
            int? inlineSize = null;
            if (swiftTypeInfo.MetadataPtr != IntPtr.Zero)
            {
                unsafe
                {
                    inlineSize = (int)swiftTypeInfo.ValueWitnessTable->Size;
                }
            }

            // Compute ABI field layout for frozen structs (used by ARM64 thunk register decomposition).
            // Each stored instance property is classified as: i (integer), f (float), b (bool), p (pointer).
            // Nested frozen structs are recursively flattened. Layout is null if any field can't be classified.
            string? abiFieldLayout = null;
            if ((flags & TypeRecordFlags.Frozen) != 0)
            {
                abiFieldLayout = ComputeAbiFieldLayout(structDecl);
            }

            // Derive the struct's inline (size, alignment) from its own stored fields, so that
            // embedding it as a field of another frozen struct's blitted Buffer reserves its true
            // width instead of one pointer. Only a frozen struct has a layout that is knowable from
            // its declaration; a non-frozen one is opaque.
            //
            // A struct whose declaration was in hand and whose layout still could not be derived is
            // recorded as indeterminate rather than left unmarked. The single-pointer clamp on an
            // unmarked record exists for records this parser never saw at all — module-database
            // entries and supplement synthesizations — and a struct that reaches a Buffer field
            // through a wrapper its container cannot see past (an Optional field leaves the container
            // frozen, since the container only stores `Swift.Optional`) would otherwise reserve one
            // pointer for a type of any width. That covers both a struct declared without `@frozen`
            // and one declared `@frozen` whose flag was cleared because a stored field's type never
            // resolved or resolved to an opaque struct.
            DeclaredValueLayout? declaredLayout = null;
            if ((flags & TypeRecordFlags.Frozen) != 0)
                declaredLayout = TryComputeDeclaredStructLayout(structDecl);

            bool declaredLayoutIndeterminate = declaredLayout is null;

            // An over-alignment travels with the type wherever it is stored, and it invalidates a size
            // the Buffer walk may otherwise know exactly (from live metadata or a persisted
            // inlineSize), so it rides its own flag rather than the declared-layout lane. Recorded for
            // every struct, frozen or not, and propagated from stored fields so a container of an
            // over-aligned type is over-aligned too.
            bool hasUnknownCustomAlignment = CarriesUnknownCustomAlignment(structDecl);

            var typeRecord = new TypeRecord
            {
                SwiftTypeName = structDecl.SwiftTypeName,
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName(@namespace, csharpTypeIdentifier),
                SwiftTypeInfo = swiftTypeInfo,
                MetadataAccessor = structDecl.MetadataAccessor,
                Flags = flags,
                Kind = TypeRecordKind.Struct,
                InlineSize = inlineSize,
                DeclaredLayout = declaredLayout,
                DeclaredLayoutIndeterminate = declaredLayoutIndeterminate,
                HasUnknownCustomAlignment = hasUnknownCustomAlignment,
                AbiFieldLayout = abiFieldLayout,
                ProtocolConformances = BuildDirectProtocolConformances(structDecl.Conformances),
                AvailabilityAnnotations = AvailabilityHelpers.MergeAvailabilityFromAncestors(
                    memberAnnotations: null, startDecl: structDecl),
            };

            _moduleDatabase.Register(structDecl.SwiftTypeName, typeRecord, ConflictPolicy.Overwrite);

            // Cross-module nested type (e.g. `extension ForeignModule.ForeignType { struct Nested {} }`):
            // the SwiftTypeName starts with the foreign module, so the standard module-keyed lookup
            // in TypeDatabase routes to that module's database — which doesn't know about us. Mirror
            // the record into the foreign module's database (if loaded) so enum case extractor /
            // property type resolution can find it without changing the Swift-name truth.
            if (emittingModuleName != namedTypeSpec.Module &&
                _typeDatabase is TypeDatabase concreteDatabase)
            {
                concreteDatabase.RegisterCrossModuleType(structDecl.SwiftTypeName, typeRecord);
            }
        }

        /// <summary>
        /// Projects a type's <see cref="TypeConformance"/> list (or a protocol's
        /// <c>InheritedProtocols</c>) into the <see cref="TypeRecord.ProtocolConformances"/>
        /// shape: a deduplicated list of <see cref="SwiftTypeName"/>s carrying only the
        /// <em>direct</em> conformance edges. Transitive resolution (e.g. <c>Hashable</c>
        /// satisfying a <c>: Equatable</c> bound) is performed at filter time by walking
        /// each entry's own record — we don't expand here so each kind stores the same
        /// shape (struct/class/enum: their declared protocols; protocol: its inherited
        /// protocols) and the persisted XML stays bounded.
        /// </summary>
        private static IReadOnlyList<SwiftTypeName> BuildDirectProtocolConformances(
            IEnumerable<TypeConformance> conformances)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var result = new List<SwiftTypeName>();
            foreach (var c in conformances)
            {
                var qualified = c.Protocol.ModuleQualifiedName;
                if (string.IsNullOrEmpty(qualified))
                    continue;
                if (qualified.Contains('<'))
                    continue;
                if (seen.Add(qualified))
                    result.Add(c.Protocol);
            }
            return result;
        }

        /// <summary>
        /// Same shape as <see cref="BuildDirectProtocolConformances"/> but sourced from
        /// a protocol's inherited-protocols list (a list of <see cref="NamedTypeSpec"/>s
        /// rather than <see cref="TypeConformance"/>s). Skips entries that don't look
        /// like module-qualified type names.
        /// </summary>
        private static IReadOnlyList<SwiftTypeName> BuildInheritedProtocolConformances(
            IEnumerable<NamedTypeSpec> inheritedProtocols)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var result = new List<SwiftTypeName>();
            foreach (var p in inheritedProtocols)
            {
                if (p.Name is null || p.Name.Contains('<'))
                    continue;
                if (!p.Name.Contains('.'))
                    continue;
                SwiftTypeName name;
                try
                {
                    name = SwiftTypeName.FromModuleQualifiedName(p.Name);
                }
                catch (ArgumentException)
                {
                    continue;
                }
                if (seen.Add(name.ModuleQualifiedName))
                    result.Add(name);
            }
            return result;
        }

        /// <summary>
        /// Computes the ABI field layout string for a frozen struct by classifying each stored
        /// instance property as integer (i), float (f), bool (b), or pointer (p).
        /// Nested frozen structs are recursively flattened.
        /// Returns null if any field cannot be classified (e.g., generic, existential, non-frozen nested struct).
        /// </summary>
        private string? ComputeAbiFieldLayout(StructDecl structDecl)
        {
            var fields = new List<string>();

            foreach (var propertyDecl in structDecl.Properties)
            {
                // Skip computed/static properties — only stored instance properties affect ABI layout
                if (propertyDecl.IsStatic || !propertyDecl.HasStorage)
                    continue;

                if (propertyDecl.SwiftTypeSpec is not NamedTypeSpec namedType)
                {
                    _logger.LogDebug("ABI layout: field '{Field}' in '{Type}' is not a NamedTypeSpec — falling back to @_cdecl.",
                        propertyDecl.Name, structDecl.Name);
                    return null; // Can't classify (e.g., tuple, closure, protocol composition)
                }

                var fieldLayout = ClassifyFieldType(namedType);
                if (fieldLayout == null)
                {
                    _logger.LogDebug("ABI layout: field '{Field}' (type {FieldType}) in '{Type}' cannot be classified — falling back to @_cdecl.",
                        propertyDecl.Name, namedType.Name, structDecl.Name);
                    return null; // Can't classify — layout unknown
                }

                fields.Add(fieldLayout);
            }

            return fields.Count > 0 ? string.Join(",", fields) : null;
        }

        /// <summary>
        /// Derives a frozen struct's inline (size, alignment) by walking its stored instance fields in
        /// declaration order — Swift never reorders them — so that embedding the struct in another
        /// frozen struct's blitted Buffer reserves its real width rather than a single pointer.
        /// Returns null when any field's own layout is not derivable, which the caller records as
        /// indeterminate so a containing Buffer fails closed instead of guessing.
        ///
        /// <para>
        /// Safe to resolve nested field types from the database here: <see cref="ProcessStructProperties"/>
        /// runs before registration and recursively processes each stored field's type — including the
        /// payload of a same-module <c>Optional</c> field, whose outer name belongs to the stdlib — so a
        /// nested struct's own record (and derived layout) already exists. Swift forbids a value type
        /// from storing itself, so the walk cannot recurse forever. A field type that is still missing
        /// (a reference cycle broken mid-walk, say) resolves to null and marks this layout
        /// indeterminate, which is the fail-closed direction.
        /// </para>
        /// </summary>
        /// <summary>
        /// True when <paramref name="decl"/> declares an <c>@_alignment(N)</c> the ABI descriptor
        /// does not spell out, or stores something that does. Swift takes a value type's alignment
        /// as the maximum of what it stores inline — a struct's fields, an enum's associated values
        /// — so the unknown travels outward: a container of an over-aligned type is itself
        /// over-aligned, and neither can be mirrored by a Buffer's pointer-word fields.
        /// </summary>
        private bool CarriesUnknownCustomAlignment(TypeDecl decl)
            => DeclCarriesUnknownCustomAlignment(decl, new HashSet<string>(StringComparer.Ordinal));

        /// <summary>
        /// True when <paramref name="spec"/> stores an over-aligned type inline. Peels every
        /// <c>Optional</c> layer and walks tuple elements, because both store their payload inline
        /// and therefore inherit its alignment — stopping at the first layer would let
        /// <c>Aligned??</c> or <c>(Aligned, Int)</c> leave the container unflagged.
        ///
        /// <para>
        /// Every type is answered from its own declaration as well as from its record, and either
        /// source alone can carry the answer. The declaration is what makes the walk order-free: a
        /// record exists only once its type has been registered, so a record-only walk would answer
        /// "not over-aligned" from a record that simply does not exist yet, and a recursive graph (an
        /// enum and the struct that stores it) has no order in which every record exists first. The
        /// declarations are all in hand before any of them is registered. The record is what covers a
        /// type this module did not write: one from another module has no declaration here, and one
        /// retained here only to host this module's extension members has a partial one.
        /// </para>
        /// </summary>
        private bool SpecCarriesUnknownCustomAlignment(TypeSpec? spec)
            => SpecCarriesUnknownCustomAlignment(spec, new HashSet<string>(StringComparer.Ordinal));

        private bool SpecCarriesUnknownCustomAlignment(TypeSpec? spec, HashSet<string> visiting)
        {
            switch (spec)
            {
                case TupleTypeSpec tuple:
                    foreach (var element in tuple.Elements)
                    {
                        if (SpecCarriesUnknownCustomAlignment(element, visiting))
                            return true;
                    }
                    return false;

                case NamedTypeSpec named:
                    if (named.Name == "Swift.Optional" && named.GenericParameters.Count == 1)
                        return SpecCarriesUnknownCustomAlignment(named.GenericParameters[0], visiting);

                    // A specialization stores its type arguments inline wherever the generic type is a
                    // value type, but the declaration carries only the unbound parameter — walking
                    // `Box<Aligned>`'s declaration finds `T` and never reaches `Aligned`. Reading the
                    // arguments here keeps the payload's alignment attached to the specialization.
                    // Arguments hang off every segment of a nested name, not just the outermost one
                    // (`Outer<Plain>.Inner<Aligned>` carries one on each), so the whole chain is read.
                    // A generic that does *not* store its argument inline — a class, a container that
                    // heaps its elements, a nested type that never mentions its parent's parameter — is
                    // over-flagged rather than under-flagged, which costs a Buffer projection instead
                    // of corrupting one.
                    for (var segment = named; segment is not null; segment = segment.InnerType)
                    {
                        foreach (var genericArgument in segment.GenericParameters)
                        {
                            if (SpecCarriesUnknownCustomAlignment(genericArgument, visiting))
                                return true;
                        }
                    }

                    // The record is consulted first and only for a positive answer, so it can add
                    // alignment this walk would otherwise miss without being able to withhold any: a
                    // type this module declares may have no record yet, and answering "no" from its
                    // absence is what made the old walk depend on declaration order. It earns its place
                    // for a foreign type retained here to host this module's extension members, whose
                    // declaration is a partial view — its stored properties may be absent entirely —
                    // of a type its own module has already described completely.
                    if (TryGetTypeRecord(named, out var record) && record.HasUnknownCustomAlignment)
                        return true;

                    return _typeDecls.TryGetValue(DeclLookupKey(named), out var localDecl) &&
                           DeclCarriesUnknownCustomAlignment(localDecl, visiting);

                default:
                    return false;
            }
        }

        /// <summary>
        /// The key under which <paramref name="named"/> would appear in the module's declaration map,
        /// which stores every type under one flat module-qualified name and no generic arguments. A
        /// nested type reaches this walk as an outer name carrying an inner chain
        /// (<c>Outer</c> + <c>.Inner</c>), so a key built from the outer name alone would silently
        /// answer from the enclosing type's fields instead of the nested type's.
        /// </summary>
        private static NamedTypeSpec DeclLookupKey(NamedTypeSpec named)
        {
            if (named.InnerType is null)
                return new NamedTypeSpec(named.Name);

            var flattened = new StringBuilder(named.Name);
            for (var inner = named.InnerType; inner is not null; inner = inner.InnerType)
            {
                flattened.Append('.');
                flattened.Append(inner.Name);
            }

            return new NamedTypeSpec(flattened.ToString());
        }

        /// <summary>
        /// True when <paramref name="decl"/> is over-aligned itself or stores something that is.
        /// A type already on the walk contributes nothing further — whatever it stores is being
        /// examined by the frame that put it there — so re-entering it is a cycle to cut, not an
        /// answer to trust.
        /// </summary>
        private bool DeclCarriesUnknownCustomAlignment(TypeDecl decl, HashSet<string> visiting)
        {
            switch (decl)
            {
                case StructDecl structDecl:
                    if (!visiting.Add(structDecl.SwiftTypeName.ModuleQualifiedName))
                        return false;
                    if (structDecl.HasCustomAlignment)
                        return true;
                    foreach (var propertyDecl in structDecl.Properties)
                    {
                        if (propertyDecl.IsStatic || !propertyDecl.HasStorage)
                            continue;
                        if (SpecCarriesUnknownCustomAlignment(propertyDecl.SwiftTypeSpec, visiting))
                            return true;
                    }
                    return false;

                case EnumDecl enumDecl:
                    if (!visiting.Add(enumDecl.SwiftTypeName.ModuleQualifiedName))
                        return false;
                    if (enumDecl.HasCustomAlignment)
                        return true;
                    foreach (var enumCase in enumDecl.Cases)
                    {
                        foreach (var associatedValue in enumCase.AssociatedValues)
                        {
                            if (SpecCarriesUnknownCustomAlignment(associatedValue, visiting))
                                return true;
                        }
                    }
                    return false;

                // A class is stored as one pointer wherever it appears, so its own contents cannot
                // raise a container's alignment.
                default:
                    return false;
            }
        }

        private DeclaredValueLayout? TryComputeDeclaredStructLayout(StructDecl structDecl)
        {
            // `@_alignment(N)` raises the struct's alignment above what its fields require, which moves
            // both its own interior padding and the offset it takes inside a container. The ABI
            // descriptor records only that the attribute is present, so N is unknowable here and a
            // field walk would under-state the width — decline rather than derive a smaller layout.
            if (structDecl.HasCustomAlignment)
            {
                _logger.LogDebug("Declared layout: '{Type}' declares a custom alignment whose value the ABI descriptor omits — layout marked indeterminate.",
                    structDecl.Name);
                return null;
            }

            var accumulator = new SwiftValueLayout.DeclaredLayoutAccumulator();

            foreach (var propertyDecl in structDecl.Properties)
            {
                // Only stored instance properties occupy the value's layout. A static stored property
                // lives in type metadata, and a computed property has no storage at all.
                if (propertyDecl.IsStatic || !propertyDecl.HasStorage)
                    continue;

                if (propertyDecl.SwiftTypeSpec is not NamedTypeSpec namedType)
                    return null; // tuple / closure / protocol composition — width not derivable here

                var fieldLayout = TryResolveDeclaredFieldLayout(namedType);
                if (fieldLayout is null)
                {
                    _logger.LogDebug("Declared layout: field '{Field}' (type {FieldType}) in '{Type}' is not derivable — layout marked indeterminate.",
                        propertyDecl.Name, namedType.Name, structDecl.Name);
                    return null;
                }

                accumulator.Add(fieldLayout.Value);
            }

            return accumulator.Result;
        }

        /// <summary>
        /// Resolves one stored field's Swift inline (size, alignment) for
        /// <see cref="TryComputeDeclaredStructLayout"/>, or null when it is not soundly derivable.
        /// Declining is always safe: it propagates to an indeterminate containing layout, which makes
        /// a Buffer that would embed the containing type fail closed.
        /// </summary>
        private DeclaredValueLayout? TryResolveDeclaredFieldLayout(NamedTypeSpec fieldType)
        {
            // A fixed-width scalar's Swift alignment equals its size (Bool 1, Int16 2, Int32 4, Int64 8).
            if (SwiftValueLayout.TryGetFixedWidthPrimitiveSize(fieldType, out int primitiveSize))
                return new DeclaredValueLayout(primitiveSize, primitiveSize);

            if (fieldType.Name == "Swift.Optional" && fieldType.GenericParameters.Count == 1)
            {
                if (fieldType.GenericParameters[0] is not NamedTypeSpec innerType)
                    return null;

                // Optional<fixed-width scalar> gains a discriminator byte (except Bool, which has
                // spare bit patterns); either way it keeps the payload's alignment.
                if (SwiftValueLayout.TryGetOptionalPrimitiveInlineSize(innerType, out int optionalSize) &&
                    SwiftValueLayout.TryGetFixedWidthPrimitiveSize(innerType, out int innerPrimitiveSize))
                    return new DeclaredValueLayout(optionalSize, innerPrimitiveSize);

                // Optional over a payload that carries pointers — a class reference, or a value type
                // with a reference field — folds `.none` into the pointer's spare bit patterns and so
                // keeps the payload's exact size. Every other payload's spare-inhabitant count is not
                // derivable from the declaration (a struct of a single Bool has 254 of them, a struct
                // of a single Int32 has none), so decline rather than assume a tag byte.
                if (!TryGetTypeRecord(innerType, out var innerRecord))
                    return null;
                if (innerRecord.Kind != TypeRecordKind.Class &&
                    (innerRecord.Flags & TypeRecordFlags.RequiresMemoryManagement) == 0)
                    return null;
                return TryResolveDeclaredFieldLayout(innerType);
            }

            // A remaining generic instantiation's size is a per-argument property the bare record
            // cannot carry (ClosedRange<Int> is 16 bytes, ClosedRange<Float> 8).
            if (fieldType.ContainsGenericParameters || fieldType.IsAny)
                return null;

            if (!TryGetTypeRecord(fieldType, out var record))
                return null;

            // An `@_alignment(N)` whose N the descriptor omits: the field's own offset inside this
            // struct is unknowable, so no size for it can be placed correctly. Checked ahead of the
            // persisted-size arm below, which a record loaded from a module database can reach with
            // no declaredLayout attribute of its own.
            if (record.HasUnknownCustomAlignment)
                return null;

            // A class reference is exactly one pointer, pointer-aligned.
            if (record.Kind == TypeRecordKind.Class)
                return new DeclaredValueLayout(IntPtr.Size, IntPtr.Size);

            if (record.Kind != TypeRecordKind.Struct)
                return null; // enums: see the payload/spare-bit note on RegisterEnumType

            // A nested struct already derived its own layout (ProcessStructProperties ordering).
            if (record.DeclaredLayout is { } nested)
                return nested;
            if (record.DeclaredLayoutIndeterminate)
                return null;

            // A reference-bearing value type declared outside this module carries its measured width
            // as inlineSize (Swift.String is 16, AnyHashable 40); such a type contains pointers, so it
            // is pointer-aligned. A trivial type with only a persisted size has no alignment source
            // here (an 8-byte struct of two Int32s aligns to 4, not 8), so it declines.
            if (record.InlineSize is { } persistedSize &&
                (record.Flags & TypeRecordFlags.RequiresMemoryManagement) != 0)
                return new DeclaredValueLayout(persistedSize, IntPtr.Size);

            return null;
        }

        /// <summary>
        /// Classifies a single field type for ABI layout purposes.
        /// Returns a layout fragment encoding register FILE and byte WIDTH: integer "i8/i4/i2/i1",
        /// float "f8/f4", bool "b1", pointer "p8" — or a comma-separated list for nested frozen
        /// structs (e.g., "i4,f4" for a struct with Int32 and Float).
        /// Returns null if the type cannot be classified.
        ///
        /// The width suffix lets the thunk emitter compute the real in-memory field offset (natural
        /// alignment) and pick a width-correct store instruction. A bare letter with no digit (the
        /// legacy format produced before widths were tracked) is parsed back as a full 8-byte slot,
        /// preserving behaviour for pre-existing type databases.
        /// </summary>
        private string? ClassifyFieldType(NamedTypeSpec namedType)
        {
            // CGFloat (either module-qualified spelling — see AppleFrameworkRegistry SSOT) is an
            // 8-byte float scalar, same as Swift.Double. Handled before the switch because a
            // predicate call can't be a constant `case` label.
            if (AppleFrameworkRegistry.IsCGFloat(namedType.Name))
                return "f8";

            // Primitive scalar types — the digit is the field's byte width.
            switch (namedType.Name)
            {
                case "Swift.Int":
                case "Swift.UInt":
                case "Swift.Int64":
                case "Swift.UInt64":
                    return "i8";

                case "Swift.Int32":
                case "Swift.UInt32":
                    return "i4";

                case "Swift.Int16":
                case "Swift.UInt16":
                    return "i2";

                case "Swift.Int8":
                case "Swift.UInt8":
                    return "i1";

                case "Swift.Float":
                    return "f4";

                case "Swift.Double":
                    return "f8";

                case "Swift.Bool":
                    return "b1";

                case "Swift.OpaquePointer":
                case "Swift.UnsafeRawPointer":
                case "Swift.UnsafeMutableRawPointer":
                    return "p8";
            }

            // Generic types can't be classified without specialization
            if (namedType.ContainsGenericParameters)
            {
                // Special case: Optional wraps a classifiable inner type
                if (namedType.Name == "Swift.Optional" && namedType.GenericParameters.Count == 1)
                {
                    // Optional<class> is a single nullable pointer — no tag
                    if (namedType.GenericParameters[0] is NamedTypeSpec innerType)
                    {
                        if (TryGetTypeRecord(innerType, out var innerRecord) && innerRecord.Kind == TypeRecordKind.Class)
                            return "p8";

                        // Swift only adds a 1-byte discriminator tag to an Optional when the payload
                        // uses EVERY bit pattern of its storage — i.e. the fixed-width integer/float
                        // scalars. Every other payload (Bool, pointers, class refs, spare-tag enums,
                        // structs carrying spare bits) folds `.none` into a spare inhabitant, keeping
                        // the SAME size with no tag. This hand-rolled grammar can't derive those
                        // widths, so it must decline (route to @_cdecl) rather than fabricate
                        // `{inner},i1` and ship a too-wide field. The tag-adding set is shared with
                        // the register oracle (TypeLowering.LowerOptional) via SwiftValueLayout
                        // so the two can't drift.
                        if (SwiftValueLayout.HasAppendedOptionalTag(innerType.Name))
                        {
                            var innerLayout = ClassifyFieldType(innerType);
                            if (innerLayout != null)
                                return $"{innerLayout},i1";
                        }
                    }
                    return null;
                }

                // UnsafePointer<T>, UnsafeMutablePointer<T> — pointer regardless of T
                if (namedType.Name is "Swift.UnsafePointer" or "Swift.UnsafeMutablePointer")
                    return "p8";

                return null;
            }

            // Existential types can't be classified
            if (namedType.IsAny)
                return null;

            // Look up in type database for struct/class/enum
            if (!TryGetTypeRecord(namedType, out var record))
                return null;

            switch (record.Kind)
            {
                case TypeRecordKind.Class:
                    return "p8"; // Class reference is always a pointer

                case TypeRecordKind.Enum:
                    if (record.Flags.HasFlag(TypeRecordFlags.SimpleEnum))
                    {
                        // Simple enum occupies one integer slot sized by its raw value. A null
                        // InlineSize means the size was never measured (e.g. a cross-module
                        // dependency emitted without a layout) — decline rather than fabricate an
                        // 8-byte field, which silently inflates the usual 1-byte enum. See Finding 44.
                        if (!record.InlineSize.HasValue)
                            return null;
                        return $"i{NormalizeFieldWidth(record.InlineSize.Value)}";
                    }
                    return null; // Complex enum — can't classify without deeper analysis

                case TypeRecordKind.Struct:
                    // Non-frozen struct — layout unknown at compile time
                    if (!record.Flags.HasFlag(TypeRecordFlags.Frozen))
                        return null;

                    // If the nested struct already has a computed ABI layout, use it
                    if (!string.IsNullOrEmpty(record.AbiFieldLayout))
                        return record.AbiFieldLayout;

                    // Frozen struct without layout — e.g., cross-module dependency emitted by an older
                    // generator that predates abiLayout persistence. This causes the entire parent struct's
                    // layout to become null, routing the function to @_cdecl instead of native thunk.
                    return null;

                default:
                    return null;
            }
        }

        /// <summary>
        /// Rounds a raw byte size up to the nearest ABI field-width bucket (1, 2, 4, or 8). Used so a
        /// simple enum's raw-value size encodes as a power-of-two width the thunk emitter can align to.
        /// </summary>
        private static int NormalizeFieldWidth(int size)
        {
            if (size <= 1) return 1;
            if (size <= 2) return 2;
            if (size <= 4) return 4;
            return 8;
        }

        /// <summary>
        /// Processes an enum declaration and registers it in the type database.
        /// </summary>
        /// <param name="namedTypeSpec">Spec for the enum's name, module, etc.</param>
        /// <param name="enumDecl">The enum declaration node.</param>
        private void ProcessEnum(NamedTypeSpec namedTypeSpec, EnumDecl enumDecl)
        {
            // Quarantined at ingestion (malformed ABI record) — withhold from the database and skip
            // metadata synthesis. See ProcessStruct for the rationale.
            if (enumDecl.IsIngestionQuarantined)
                return;

            // Get metadata pointer if the enum has a metadata accessor.
            // Skip generic enums for the same reason as generic structs (see ProcessStruct).
            IntPtr metadataPtr = IntPtr.Zero;
            if (!string.IsNullOrEmpty(enumDecl.MetadataAccessor) && !enumDecl.IsGeneric)
            {
                try
                {
                    metadataPtr = DynamicLibraryLoader.invoke(_dylibPath, enumDecl.MetadataAccessor);
                }
                catch
                {
                    // If metadata accessor fails, continue with zero pointer
                    _logger.LogWarning($"Failed to get metadata for enum '{enumDecl.Name}'. Continuing without metadata.");
                }
            }

            var swiftTypeInfo = new SwiftTypeInfo { MetadataPtr = metadataPtr };
            TypeRecordFlags flags = CalculateEnumFlags(enumDecl);

            if (!enumDecl.IsSpiProtected)
                RegisterEnumType(namedTypeSpec, enumDecl, swiftTypeInfo, flags);

            // As for a struct: later passes read whether the enum is loadable to clients.
            _declaredFrozen.TryAdd(enumDecl, enumDecl.IsFrozen);
            enumDecl.IsFrozen = (flags & TypeRecordFlags.Frozen) != 0;
        }

        /// <summary>
        /// Determines the flags for an enum type.
        /// </summary>
        /// <param name="enumDecl">The enum declaration.</param>
        /// <returns>The type record flags.</returns>
        private TypeRecordFlags CalculateEnumFlags(EnumDecl enumDecl)
        {
            TypeRecordFlags flags = TypeRecordFlags.None;

            // Same ABI shape test the struct path uses (Escapable listed, Copyable absent). An enum
            // can be `~Copyable` exactly as a struct can, and every downstream reader of this flag —
            // the @_cdecl parameter mapper's move-in/borrow lowering, the wrapper eligibility gates,
            // the payload-construction selection — asks about the FLAG, not about the declaration
            // kind. Leaving it unset for enums meant a `~Copyable` enum was indistinguishable from a
            // copyable one at every one of those seams, so it silently took the copy path whose
            // value-witness `initializeWithCopy` is `__swift_cannot_copy_noncopyable_type` — an
            // unconditional trap rather than a compile error.
            if (enumDecl.Conformances.Any(c => c.Protocol.ToString() == "Swift.Escapable") &&
                !enumDecl.Conformances.Any(c => c.Protocol.ToString() == "Swift.Copyable"))
                flags |= TypeRecordFlags.NonCopyable;

            // A frozen enum whose payload, stored inline, is address-only to clients is address-only
            // itself: Swift passes and returns it through memory, as it does a struct storing one.
            if (enumDecl.IsFrozen
                && (enumDecl.IsObjC || !DeclarationStoresClientAddressOnlyValue(enumDecl, new NamedTypeSpec(enumDecl.SwiftTypeName.ModuleQualifiedName),
                    bound: null, new HashSet<string>(StringComparer.Ordinal))))
                flags |= TypeRecordFlags.Frozen;

            // Enums with associated values may require memory management
            // depending on the types of the associated values
            if (enumDecl.HasAssociatedValueCases)
            {
                // For now, mark enums with associated values as requiring memory management
                // A more sophisticated check would examine the associated value types
                flags |= TypeRecordFlags.RequiresMemoryManagement;
            }

            if ((enumDecl.IsSimpleEnum || enumDecl.IsStringRawValueSimpleEnum) &&
                EnumHandler.CanSafelyEmitAsSimpleEnum(enumDecl))
                flags |= TypeRecordFlags.SimpleEnum;

            // Single-case no-payload enums have TypeMetadata.Size == 0 and cannot be
            // emitted as ISwiftObject (SafeHandle allocations break). They're also not
            // simple/raw-value enums, so EnumHandler skips them entirely. Mark the record
            // so member-level validators drop references to them.
            bool emitsAsSimple =
                (enumDecl.IsSimpleEnum && EnumHandler.CanSafelyEmitAsSimpleEnum(enumDecl)) ||
                (enumDecl.IsStringRawValueSimpleEnum && EnumHandler.CanSafelyEmitAsSimpleEnum(enumDecl));
            if (!emitsAsSimple &&
                !enumDecl.IsNamespaceEnum &&
                enumDecl.Cases.Count == 1 &&
                !enumDecl.HasAssociatedValueCases)
            {
                flags |= TypeRecordFlags.Unemittable;
            }

            return flags;
        }

        /// <summary>
        /// Inserts an enum's details into the type database.
        /// </summary>
        /// <param name="namedTypeSpec">The Swift type specification, including module name.</param>
        /// <param name="enumDecl">The enum declaration node.</param>
        /// <param name="swiftTypeInfo">Pointer to the Swift metadata plus ValueWitnessTable.</param>
        /// <param name="flags">The type record flags.</param>
        private void RegisterEnumType(
            NamedTypeSpec namedTypeSpec,
            EnumDecl enumDecl,
            SwiftTypeInfo swiftTypeInfo,
            TypeRecordFlags flags)
        {
            var emittingModuleName = ResolveEmittingModuleName(enumDecl, namedTypeSpec);
            var @namespace = _namespacePatternResolver.ResolveNamespace(emittingModuleName);
            var rawIdentifier = RawTypeIdentifier(enumDecl, namedTypeSpec, emittingModuleName);
            var csharpTypeIdentifier = string.Join(".",
                rawIdentifier.Split('.').Select(NameProvider.ToPascalCaseForTypeName));

            // Compute InlineSize from SwiftTypeInfo if metadata is available.
            int? inlineSize = null;
            if (swiftTypeInfo.MetadataPtr != IntPtr.Zero)
            {
                unsafe
                {
                    inlineSize = (int)swiftTypeInfo.ValueWitnessTable->Size;
                }
            }

            var enumCSharpTypeName = CSharpTypeName.FromNamespaceAndName(@namespace, csharpTypeIdentifier);
            var typeRecord = new TypeRecord
            {
                SwiftTypeName = enumDecl.SwiftTypeName,
                CSharpTypeName = enumCSharpTypeName,
                // A simple enum's floored cases are refused on their way to Swift (SimpleEnumCaseFloors).
                HasCaseFloorGuard = (flags & TypeRecordFlags.SimpleEnum) != 0 && SimpleEnumCaseFloors.NeedsGuard(enumDecl),
                // A non-@objc enum's raw values are in no input, so its values cross as the case tag.
                RawValueCrossesAsCaseTag = (flags & TypeRecordFlags.SimpleEnum) != 0 && enumDecl.CrossesAsCaseTag,
                CaseTagCount = (flags & TypeRecordFlags.SimpleEnum) != 0 && enumDecl.CrossesAsCaseTag ? enumDecl.Cases.Count : 0,
                // An @objc enum is a C enum, stored as its raw value; any other Swift enum stores its case tag.
                SimpleEnumStorage = (flags & TypeRecordFlags.SimpleEnum) == 0
                    ? SimpleEnumStorage.Unknown
                    : enumDecl.IsObjC ? SimpleEnumStorage.RawValue : SimpleEnumStorage.CaseTag,
                // A simple enum that does not cross as its raw value maps its constants to its cases by name.
                CrossingCases = (flags & TypeRecordFlags.SimpleEnum) != 0 && (flags & TypeRecordFlags.OptionSet) == 0 && !SimpleEnumCrossing.CrossesAsRawValue(enumDecl)
                    ? SimpleEnumCrossing.BuildCases(enumDecl)
                    : null,
                CrossingSlotCount = (flags & TypeRecordFlags.SimpleEnum) != 0 && (flags & TypeRecordFlags.OptionSet) == 0 && !SimpleEnumCrossing.CrossesAsRawValue(enumDecl)
                    ? SimpleEnumCrossing.SlotCount(enumDecl)
                    : 0,
                CrossingNameKeyed = (flags & TypeRecordFlags.SimpleEnum) != 0 && (flags & TypeRecordFlags.OptionSet) == 0 && !SimpleEnumCrossing.CrossesAsRawValue(enumDecl)
                    && enumDecl.HasNameKeyedCaseValues,
                SwiftTypeInfo = swiftTypeInfo,
                MetadataAccessor = enumDecl.MetadataAccessor,
                Flags = flags,
                Kind = TypeRecordKind.Enum,
                RawValueTypeName = enumDecl.RawValueTypeName,
                InlineSize = inlineSize,
                // A payload-carrying enum stored in a frozen struct's Buffer is reference-managed and
                // is NOT one pointer wide (an `enum { case none; case some(String) }` is 16 bytes,
                // folded into the payload's spare bits). Its width depends on spare-bit tag packing
                // across every case payload, which is not derivable from the declaration, so mark it
                // indeterminate and let the Buffer walk fail closed rather than blit at a guess.
                // A simple (no-payload) enum is not reference-managed and never takes that path — it
                // emits as a typed C# enum field — so its derivation is left unattempted.
                DeclaredLayoutIndeterminate = (flags & TypeRecordFlags.SimpleEnum) == 0,
                // Same unknowable `@_alignment(N)` as on a struct: it invalidates the measured
                // inlineSize above for placement purposes, so it rides its own flag. An enum also
                // takes the alignment of the payloads it stores inline, and the ABI descriptor spells
                // the attribute out only on the type that declares it — so an enum wrapping an
                // over-aligned payload looks unannotated and has to inherit the poison explicitly.
                HasUnknownCustomAlignment = CarriesUnknownCustomAlignment(enumDecl),
                ProtocolConformances = BuildDirectProtocolConformances(enumDecl.Conformances),
                AvailabilityAnnotations = AvailabilityHelpers.MergeAvailabilityFromAncestors(
                    memberAnnotations: null, startDecl: enumDecl),
            };

            _moduleDatabase.Register(enumDecl.SwiftTypeName, typeRecord, ConflictPolicy.Overwrite);

            // See RegisterStructType for the cross-module nested mirror rationale.
            if (emittingModuleName != namedTypeSpec.Module &&
                _typeDatabase is TypeDatabase concreteDatabase)
            {
                concreteDatabase.RegisterCrossModuleType(enumDecl.SwiftTypeName, typeRecord);
            }
        }

        /// <summary>
        /// Inserts a class's details into the type database.
        /// </summary>
        /// <param name="namedTypeSpec">The Swift type specification, including module name.</param>
        /// <param name="classDecl">The class declaration node.</param>
        /// <param name="swiftTypeInfo">Pointer to the Swift metadata plus ValueWitnessTable.</param>
        private void RegisterClassType(
            NamedTypeSpec namedTypeSpec,
            ClassDecl classDecl,
            SwiftTypeInfo swiftTypeInfo)
        {
            TypeRecordFlags flags = TypeRecordFlags.RequiresMemoryManagement;
            if (classDecl.IsObjCRooted)
                flags |= TypeRecordFlags.ObjCRooted;
            var emittingModuleName = ResolveEmittingModuleName(classDecl, namedTypeSpec);
            var @namespace = _namespacePatternResolver.ResolveNamespace(emittingModuleName);
            var rawIdentifier = RawTypeIdentifier(classDecl, namedTypeSpec, emittingModuleName);
            var csharpTypeIdentifier = string.Join(".",
                rawIdentifier.Split('.').Select(NameProvider.ToPascalCaseForTypeName));
            var typeRecord = new TypeRecord
            {
                SwiftTypeName = classDecl.SwiftTypeName,
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName(@namespace, csharpTypeIdentifier),
                SwiftTypeInfo = swiftTypeInfo,
                MetadataAccessor = $"{classDecl.MangledName}Ma",
                Flags = flags,
                Kind = TypeRecordKind.Class,
                SuperclassTypeName = ResolveSuperclassTypeName(classDecl),
                ProtocolConformances = BuildDirectProtocolConformances(classDecl.Conformances),
                AvailabilityAnnotations = AvailabilityHelpers.MergeAvailabilityFromAncestors(
                    memberAnnotations: null, startDecl: classDecl),
            };

            _moduleDatabase.Register(classDecl.SwiftTypeName, typeRecord, ConflictPolicy.Overwrite);

            // See RegisterStructType for the cross-module nested mirror rationale.
            if (emittingModuleName != namedTypeSpec.Module &&
                _typeDatabase is TypeDatabase concreteDatabase)
            {
                concreteDatabase.RegisterCrossModuleType(classDecl.SwiftTypeName, typeRecord);
            }
        }

        /// <summary>
        /// The persisted superclass reference for a class record. Normally the ABI's
        /// <see cref="ClassDecl.DirectSuperclassName"/> verbatim, but a locally-declared pure-ObjC
        /// superclass is re-anchored to the current module: a bare <c>c:objc(cs)&lt;Name&gt;</c> USR
        /// carries no module identity, so the Swift digester mis-attributes the class to an unrelated
        /// imported package in <c>superclassNames</c> (e.g. CombineCocoa's <c>ObjcDelegateProxy</c>
        /// reported as <c>Runtime.ObjcDelegateProxy</c>). Left uncorrected, the string persisted into
        /// the module database resolves to a nonexistent <c>{wrongModule}.{Name}</c> for any downstream
        /// consumer; re-anchoring it to <c>{thisModule}.{Name}</c> makes it resolve against this
        /// module's own ObjC-bridge record. Gated on the class name appearing in this module's bridge
        /// records, so a genuinely external ObjC base is left untouched.
        /// </summary>
        private SwiftTypeName? ResolveSuperclassTypeName(ClassDecl classDecl)
        {
            var directName = classDecl.DirectSuperclassName;
            if (directName == null || directName.Contains('<'))
                return null;

            var dotIdx = directName.IndexOf('.');
            if (dotIdx > 0 && _localObjCClassNames.Count > 0
                && MarshallingHelpers.IsPureObjCClassUsr(classDecl.SuperclassUsr))
            {
                var rawObjCName = MarshallingHelpers.ExtractObjCClassName(classDecl.SuperclassUsr);
                if (rawObjCName != null && _localObjCClassNames.Contains(rawObjCName)
                    && directName.Substring(0, dotIdx) != _module)
                {
                    // Keep the Swift-import (ABI-reported) simple name; only the module is wrong.
                    var simpleName = directName.Substring(dotIdx + 1);
                    return SwiftTypeName.FromModuleQualifiedName($"{_module}.{simpleName}");
                }
            }

            return SwiftTypeName.FromModuleQualifiedName(directName);
        }

        /// <summary>
        /// Processes a class declaration. Currently unimplemented.
        /// </summary>
        /// <param name="namedTypeSpec">Spec for the class's name, module, etc.</param>
        /// <param name="classDecl">The class declaration node.</param>
        private void ProcessClass(NamedTypeSpec namedTypeSpec, ClassDecl classDecl)
        {
            // Quarantined at ingestion (malformed ABI record) — withhold from the database and skip the
            // "{MangledName}Ma" metadata invoke (the mangled name is absent, so the symbol is garbage).
            // See ProcessStruct for the rationale.
            if (classDecl.IsIngestionQuarantined)
                return;

            // Get metadata pointer if possible (may fail for cross-platform builds, e.g., iOS on macOS).
            // Skip generic classes for the same reason as generic structs (see ProcessStruct).
            IntPtr metadataPtr = IntPtr.Zero;
            if (!classDecl.IsGeneric)
            {
                try
                {
                    metadataPtr = DynamicLibraryLoader.invoke(_dylibPath, $"{classDecl.MangledName}Ma");
                }
                catch
                {
                    // If metadata accessor fails (e.g., iOS dylib on macOS), continue without metadata
                    _logger.LogWarning($"Failed to get metadata for class '{classDecl.Name}'. Continuing without metadata.");
                }
            }
            var swiftTypeInfo = new SwiftTypeInfo { MetadataPtr = metadataPtr };

            if (!classDecl.IsSpiProtected)
                RegisterClassType(namedTypeSpec, classDecl, swiftTypeInfo);
        }

        /// <summary>
        /// Resolves superclass references for all classes within the current module.
        /// For each ClassDecl with a DirectSuperclassName, looks up the matching ClassDecl
        /// in the module's type declarations. Same-module matches are resolved;
        /// cross-module and ObjC base classes are left unresolved (HasExternalSuperclass = true).
        /// </summary>
        /// <summary>
        /// Post-scan pass: demotes simple enums that are used as bound generic type arguments.
        /// C# enums cannot implement interfaces (ISwiftObject), so they fail generic constraints
        /// like <c>where T : ISwiftObject</c> that are automatically added to all generic type parameters.
        /// Such enums must fall back to the class-based representation.
        /// </summary>
        private void DemoteSimpleEnumsUsedAsGenericArgs()
        {
            // Collect all type specs used as concrete generic type arguments across the module
            var enumsUsedAsGenericArgs = new HashSet<string>(StringComparer.Ordinal);

            foreach (var (_, typeDecl) in _typeDecls)
            {
                CollectBoundGenericEnumArgs(typeDecl, enumsUsedAsGenericArgs);
            }

            if (enumsUsedAsGenericArgs.Count == 0)
                return;

            // Demote any simple enum whose module-qualified name appears as a generic type argument
            foreach (var (typeSpec, typeDecl) in _typeDecls)
            {
                if (typeDecl is not EnumDecl)
                    continue;

                var swiftTypeName = SwiftTypeName.FromTypeSpec(typeSpec);
                if (!enumsUsedAsGenericArgs.Contains(swiftTypeName.ModuleQualifiedName))
                    continue;

                if (!_moduleDatabase.TryGetTypeRecord(swiftTypeName, out var record))
                    continue;

                if (!record.Flags.HasFlag(TypeRecordFlags.SimpleEnum))
                    continue;

                // A class-projected enum hands Swift its raw value (`.RawValue`), so it no longer
                // crosses as the case tag either.
                var demotedRecord = record with
                {
                    Flags = record.Flags & ~TypeRecordFlags.SimpleEnum,
                    RawValueCrossesAsCaseTag = false,
                    CaseTagCount = 0,
                    CrossingCases = null,
                    CrossingSlotCount = 0,
                };
                _moduleDatabase.Register(swiftTypeName, demotedRecord, ConflictPolicy.Overwrite);
                _logger.LogInformation($"Demoted simple enum '{swiftTypeName}' to class-based: used as generic type argument with ISwiftObject constraint.");
            }
        }

        /// <summary>
        /// Recursively collects module-qualified names of types used as concrete generic type arguments
        /// in the given type declaration's properties, methods, and subscripts.
        /// </summary>
        private void CollectBoundGenericEnumArgs(TypeDecl typeDecl, HashSet<string> result)
        {
            // Properties
            foreach (var prop in typeDecl.Properties)
            {
                CollectGenericArgsFromTypeSpec(prop.SwiftTypeSpec, result);
            }

            // Methods (return types + parameters)
            foreach (var method in typeDecl.Methods)
            {
                foreach (var arg in method.CSSignature)
                {
                    CollectGenericArgsFromTypeSpec(arg.SwiftTypeSpec, result);
                }
            }

            // Subscripts
            foreach (var subscript in typeDecl.Subscripts)
            {
                CollectGenericArgsFromTypeSpec(subscript.ReturnTypeSpec, result);
                foreach (var idx in subscript.IndexParameters)
                {
                    CollectGenericArgsFromTypeSpec(idx.SwiftTypeSpec, result);
                }
            }

            // Nested types
            foreach (var nested in typeDecl.Types)
            {
                CollectBoundGenericEnumArgs(nested, result);
            }
        }

        /// <summary>
        /// Well-known stdlib container types that are projected to constraint-free C# types.
        /// Enums used as type arguments of these containers don't need demotion because the
        /// C# projection (IReadOnlyList, T?, IReadOnlyDictionary, IReadOnlySet) has no ISwiftObject constraint.
        /// </summary>
        private static readonly HashSet<string> ConstraintFreeContainers = new(StringComparer.Ordinal)
        {
            "Swift.Array", "Swift.Optional", "Swift.Dictionary", "Swift.Set",
        };

        /// <summary>
        /// Checks whether a generic parameter at a given position in a type declaration
        /// has protocol conformance constraints that would require ISwiftObject implementation.
        /// Returns true if the parameter has conformances (meaning enums at that position need demotion).
        /// Returns true (conservative) if the type declaration is not found.
        /// </summary>
        private bool HasProtocolConstraintAtPosition(string parentTypeName, int paramIndex)
        {
            // Look up the parent type in the module's type declarations
            foreach (var (typeSpec, typeDecl) in _typeDecls)
            {
                var swiftTypeName = SwiftTypeName.FromTypeSpec(typeSpec);
                if (swiftTypeName.ModuleQualifiedName == parentTypeName)
                {
                    if (paramIndex < typeDecl.GenericParameters.Count)
                    {
                        var genericParam = typeDecl.GenericParameters[paramIndex];
                        // If the parameter has any protocol conformances, the enum needs
                        // ISwiftObject (which maps to C# interface constraints). A module-qualified
                        // marker constraint (e.g. `U : Swift.Sendable`) is dropped from
                        // GenericConformances but still makes the position non-constraint-free, so a
                        // simple enum argument there must demote (HasDroppedNominalMarkerConstraint).
                        return genericParam.GenericConformances.Count > 0
                            || genericParam.HasDroppedNominalMarkerConstraint;
                    }
                    // Parameter index out of range — conservative demotion
                    return true;
                }
            }
            // Type not found in module — conservative demotion for unknown external types
            return true;
        }

        /// <summary>
        /// Recursively extracts concrete type names used as generic type arguments from a TypeSpec.
        /// Only collects from NamedTypeSpec nodes that have generic parameters (bound generics).
        /// Skips well-known stdlib containers (Array, Optional, etc.) that are projected to
        /// constraint-free C# types, and checks generic parameter constraints for user-defined types.
        /// </summary>
        private void CollectGenericArgsFromTypeSpec(TypeSpec? typeSpec, HashSet<string> result)
        {
            if (typeSpec == null)
                return;

            if (typeSpec is NamedTypeSpec named)
            {
                if (named.ContainsGenericParameters)
                {
                    // Skip well-known stdlib containers — their C# projections have no ISwiftObject constraint
                    bool isConstraintFree = ConstraintFreeContainers.Contains(named.Name);

                    // This is a bound generic — collect concrete type arguments
                    for (int i = 0; i < named.GenericParameters.Count; i++)
                    {
                        var genericParam = named.GenericParameters[i];
                        if (genericParam is NamedTypeSpec argNamed &&
                            argNamed.HasModule() &&
                            !argNamed.ContainsGenericParameters)
                        {
                            // Only collect if the parent type's constraint at this position
                            // requires protocol conformance (ISwiftObject or interface)
                            if (!isConstraintFree && HasProtocolConstraintAtPosition(named.Name, i))
                            {
                                result.Add(argNamed.Name); // Name includes module prefix
                            }
                        }

                        // Recurse into nested generics (e.g., Array<ConstrainedBox<T, MyEnum>>)
                        CollectGenericArgsFromTypeSpec(genericParam, result);
                    }
                }
                else
                {
                    // Not a bound generic at this level, but recurse into generic params if any
                    foreach (var gp in named.GenericParameters)
                        CollectGenericArgsFromTypeSpec(gp, result);
                }
            }
            else if (typeSpec is TupleTypeSpec tuple)
            {
                foreach (var elem in tuple.Elements)
                    CollectGenericArgsFromTypeSpec(elem, result);
            }
            else if (typeSpec is ClosureTypeSpec closure)
            {
                CollectGenericArgsFromTypeSpec(closure.Arguments, result);
                CollectGenericArgsFromTypeSpec(closure.ReturnType, result);
            }
        }

        private void ResolveClassHierarchy()
        {
            var classesByName = LinkSameModuleSuperclasses(_typeDecls.Values, _logger);

            // Cross-module Swift fallback: when same-module resolution misses, look the parent
            // up in the global type database. The TypeRecord lookup covers two cases:
            //   (1) The parent class is in a different processed module (a true dependency).
            //   (2) The parent shares the current module's logical namespace but ended up in a
            //       separate processing pass (e.g. RealityFoundation Entity ↔ ModelEntity, where
            //       the umbrella Apple module structure splits the hierarchy across the parser
            //       passes).
            // Both look identical to this code: TypeRecord is present, ClassDecl is not.
            // ObjC-bridged parents (USR starts with "c:") still take the existing ObjC-rooted
            // boundary path via HasObjCSuperclass — they are not Swift class TypeRecords and
            // would not match the Kind == Class guard below in any case.
            foreach (var (_, classDecl) in classesByName)
            {
                if (classDecl.HasResolvedSuperclass)
                    continue; // Same-module already linked
                if (classDecl.HasObjCSuperclass)
                    continue; // ObjC boundary path handles this
                if (classDecl.DirectSuperclassName == null)
                    continue; // Root class
                if (classDecl.DirectSuperclassName.Contains('<'))
                    continue; // Generic-instantiated parent — out of scope (parity with RegisterClassType)

                SwiftTypeName parentName;
                try
                {
                    parentName = SwiftTypeName.FromModuleQualifiedName(classDecl.DirectSuperclassName);
                }
                catch (ArgumentException)
                {
                    continue; // Malformed name — skip rather than throw
                }

                if (_typeDatabase.TryGetTypeRecord(parentName, out var parentRecord) &&
                    parentRecord.Kind == TypeRecordKind.Class)
                {
                    classDecl.CrossModuleSuperclassRecord = parentRecord;
                    classDecl.CrossModuleSuperclassCSharpName = parentRecord.CSharpTypeName.FullyQualifiedName;
                }
            }

            // Compute IsObjCRooted via fixed-point loop.
            // A class is ObjC-rooted if it directly inherits an ObjC class (HasObjCSuperclass),
            // or if its resolved superclass is ObjC-rooted, or if the TypeDatabase has its
            // parent TypeRecord marked ObjCRooted (cross-module case).
            bool changed = true;
            while (changed)
            {
                changed = false;
                foreach (var (_, classDecl) in classesByName)
                {
                    if (classDecl.IsObjCRooted)
                        continue;

                    if (classDecl.HasObjCSuperclass)
                    {
                        classDecl.IsObjCRooted = true;
                        changed = true;
                        continue;
                    }

                    if (classDecl.ResolvedSuperclass?.IsObjCRooted == true)
                    {
                        classDecl.IsObjCRooted = true;
                        changed = true;
                        continue;
                    }

                    // A specialized superclass is left unlinked above; it is keyed without its arguments,
                    // here and in the global database.
                    if (classDecl.DirectSuperclassName != null &&
                        classDecl.ResolvedSuperclass is null &&
                        classesByName.TryGetValue(SwiftClassNativity.WithoutGenericArguments(classDecl.DirectSuperclassName), out var specializedSuperclass) &&
                        specializedSuperclass.IsObjCRooted)
                    {
                        classDecl.IsObjCRooted = true;
                        changed = true;
                        continue;
                    }

                    // Cross-module: check parent TypeRecord in the global database.
                    if (classDecl.DirectSuperclassName != null)
                    {
                        var parentSwiftName = SwiftTypeName.FromModuleQualifiedName(
                            SwiftClassNativity.WithoutGenericArguments(classDecl.DirectSuperclassName));
                        if (_typeDatabase.TryGetTypeRecord(parentSwiftName, out var parentRecord) &&
                            MarshallingHelpers.IsObjCRooted(parentRecord))
                        {
                            classDecl.IsObjCRooted = true;
                            changed = true;
                        }
                    }
                }
            }
        }

        /// <summary>
        /// Links each class of <paramref name="typeDecls"/> to its superclass when this module declares
        /// it (by name, or by the superclass USR's umbrella-module name), and unlinks the members of any
        /// cycle. Runs in <see cref="ResolveClassHierarchy"/>, and before it wherever a pass needs the
        /// hierarchy earlier (the OS symbol floor inference resolves an override's call target through
        /// the member whose vtable entry it reuses). Also marks the members a subclass of the module
        /// overrides (<see cref="SwiftOverridability.MarkSameModuleOverrides"/>). Idempotent. Returns
        /// the module's classes by module-qualified name.
        /// </summary>
        internal static Dictionary<string, ClassDecl> LinkSameModuleSuperclasses(IEnumerable<TypeDecl> typeDecls, ILogger? logger)
        {
            var classesByName = new Dictionary<string, ClassDecl>(StringComparer.Ordinal);
            foreach (var typeDecl in typeDecls)
            {
                if (typeDecl is ClassDecl classDecl)
                {
                    classesByName[classDecl.SwiftTypeName.ModuleQualifiedName] = classDecl;
                }
            }

            // Resolve each class's direct superclass
            foreach (var (_, classDecl) in classesByName)
            {
                var superName = classDecl.DirectSuperclassName;
                if (superName == null)
                    continue; // Root class

                if (classesByName.TryGetValue(superName, out var superclassDecl))
                {
                    classDecl.ResolvedSuperclass = superclassDecl;
                    continue;
                }

                // Skip USR fallback for generic-instantiated parents: the USR strips type
                // arguments, so resolving via USR would silently drop them and the emitter
                // would produce <T> instead of the concrete instantiation (e.g.
                // HistoricalScheduler : VirtualTimeScheduler<HistoricalSchedulerTimeConverter>).
                // Same-module generic-instantiated parents stay external for now.
                if (superName.Contains('<'))
                    continue;

                // Umbrella-module fallback: SuperclassNames may use the original Swift module
                // (e.g. "RealityKit.Entity") while the parent class is processed under its
                // umbrella module (e.g. "RealityFoundation.Entity"). The USR is canonical and
                // contains the umbrella module — use it as the source of truth.
                if (TryResolveSuperclassByUsr(classDecl, classesByName, out superclassDecl))
                {
                    classDecl.ResolvedSuperclass = superclassDecl;
                }
                // else: cross-module or ObjC base — leave null (HasExternalSuperclass will be true)
            }

            // Validate: detect cycles (should be impossible in valid ABI, but guard).
            // Collect all cycle participants and clear their ResolvedSuperclass to avoid
            // leaving partially-resolved inconsistent state (e.g., A→B→A where only A is cleared).
            var cycleParticipants = new HashSet<ClassDecl>(ReferenceEqualityComparer.Instance);
            foreach (var (_, classDecl) in classesByName)
            {
                CollectCycleParticipants(classDecl, cycleParticipants);
            }
            foreach (var participant in cycleParticipants)
            {
                logger?.LogWarning(
                    "Cyclic class hierarchy detected for '{ClassName}'. Clearing resolved superclass.",
                    participant.SwiftTypeName.ModuleQualifiedName);
                participant.ResolvedSuperclass = null;
            }
            // A subclass of this module may override a `public` member Swift keeps closed to other
            // modules; the member's C# projection keeps a virtual slot for that override.
            SwiftOverridability.MarkSameModuleOverrides(classesByName.Values);
            return classesByName;
        }

        /// <summary>
        /// After ResolveClassHierarchy sets IsObjCRooted on ClassDecls, update the
        /// already-registered TypeRecords to include the ObjCRooted flag.
        /// RegisterClassType runs before ResolveClassHierarchy, so the flag is stale.
        /// </summary>
        private void UpdateObjCRootedTypeRecords()
        {
            foreach (var (_, typeDecl) in _typeDecls)
            {
                if (typeDecl is ClassDecl classDecl && classDecl.IsObjCRooted)
                {
                    if (_moduleDatabase.TryGetTypeRecord(classDecl.SwiftTypeName, out var record) &&
                        !record.Flags.HasFlag(TypeRecordFlags.ObjCRooted))
                    {
                        record.Flags |= TypeRecordFlags.ObjCRooted;
                    }
                }
            }
        }

        /// <summary>
        /// Looks up a class's superclass via its USR rather than <see cref="ClassDecl.DirectSuperclassName"/>.
        /// The Swift ABI's <c>superclassNames</c> can disagree with the class's own
        /// <c>moduleName</c> when an umbrella module re-exports the parent (e.g. RealityFoundation
        /// → "RealityKit.Entity"). The USR (<c>s:17RealityFoundation6EntityC</c>) is canonical
        /// and always names the umbrella module that the parser actually keyed the class under.
        /// </summary>
        /// <returns>True when the USR-derived module-qualified name matches a class in <paramref name="classesByName"/>.</returns>
        private static bool TryResolveSuperclassByUsr(
            ClassDecl classDecl,
            Dictionary<string, ClassDecl> classesByName,
            [NotNullWhen(true)] out ClassDecl? superclassDecl)
        {
            superclassDecl = null;
            var usr = classDecl.SuperclassUsr;
            if (string.IsNullOrEmpty(usr) || !usr.StartsWith("s:", StringComparison.Ordinal))
                return false; // ObjC ("c:…") or unparseable
            if (!TryParseSwiftClassUsr(usr, out var canonicalName))
                return false;
            return classesByName.TryGetValue(canonicalName, out superclassDecl);
        }

        /// <summary>
        /// Parses a Swift class USR into its module-qualified canonical name. Returns true on success.
        /// Form: <c>s:&lt;NN&gt;&lt;Module&gt;(&lt;NN&gt;&lt;Nest&gt;C)*&lt;NN&gt;&lt;Type&gt;C</c>.
        /// Example: <c>s:17RealityFoundation6EntityC</c> → "RealityFoundation.Entity".
        /// Nested types: <c>s:5MyMod5OuterC5InnerC</c> → "MyMod.Outer.Inner".
        /// Returns false for non-Swift USRs and any USR whose final kind char is not <c>C</c> (class).
        /// Module name carries no trailing kind char in Swift mangling; intermediate nominal-type
        /// segments do — accept and skip them as long as the final segment is a class.
        /// </summary>
        internal static bool TryParseSwiftClassUsr(string usr, [NotNullWhen(true)] out string? moduleQualifiedName)
        {
            moduleQualifiedName = null;
            if (string.IsNullOrEmpty(usr) || !usr.StartsWith("s:", StringComparison.Ordinal))
                return false;
            int i = 2;
            var segments = new List<string>();
            while (i < usr.Length && char.IsDigit(usr[i]))
            {
                int digitStart = i;
                while (i < usr.Length && char.IsDigit(usr[i])) i++;
                if (!int.TryParse(usr.AsSpan(digitStart, i - digitStart), out int len) || len <= 0)
                    return false;
                if (i + len > usr.Length)
                    return false;
                segments.Add(usr.Substring(i, len));
                i += len;
                // Skip nominal-type kind char between segments. Module has none, intermediate
                // nested types each carry one (C/V/O for class/struct/enum). The final char
                // must be 'C' for the type to be a class.
                if (i < usr.Length && IsNominalKindChar(usr[i]) && HasMoreSegments(usr, i + 1))
                    i++;
            }
            if (segments.Count < 2)
                return false;
            if (i >= usr.Length || usr[i] != 'C')
                return false; // Not a class USR (could be V/O for struct/enum, P for protocol, etc.)
            moduleQualifiedName = string.Join('.', segments);
            return true;
        }

        private static bool IsNominalKindChar(char c) => c is 'C' or 'V' or 'O';

        private static bool HasMoreSegments(string usr, int from)
        {
            return from < usr.Length && char.IsDigit(usr[from]);
        }

        /// <summary>
        /// If the class participates in a cycle, adds all cycle members to the set.
        /// Uses Floyd's tortoise-and-hare algorithm, then walks the cycle to collect all participants.
        /// </summary>
        private static void CollectCycleParticipants(ClassDecl classDecl, HashSet<ClassDecl> participants)
        {
            var slow = classDecl.ResolvedSuperclass;
            var fast = classDecl.ResolvedSuperclass?.ResolvedSuperclass;
            while (fast != null)
            {
                if (ReferenceEquals(slow, fast))
                {
                    // Found a cycle — collect all members in the cycle
                    var current = slow;
                    do
                    {
                        participants.Add(current!);
                        current = current!.ResolvedSuperclass;
                    } while (!ReferenceEquals(current, slow));
                    return;
                }
                slow = slow?.ResolvedSuperclass;
                fast = fast.ResolvedSuperclass?.ResolvedSuperclass;
            }
        }

        /// <summary>
        /// Processes a protocol declaration and registers it in the type database.
        /// </summary>
        /// <param name="protocolDecl">The protocol declaration node.</param>
        /// <returns><c>true</c> if the protocol was processed successfully; otherwise, <c>false</c>.</returns>
        private bool ProcessProtocol(ProtocolDecl protocolDecl)
        {
            // Quarantined at ingestion (malformed ABI record) — withhold from the database. See
            // ProcessStruct for the rationale; emission tombstones it and its proven dependent closure.
            if (protocolDecl.IsIngestionQuarantined)
                return false;

            RegisterProtocolType(protocolDecl);
            return true;
        }

        /// <summary>
        /// Inserts a protocol's details into the type database.
        /// </summary>
        /// <param name="protocolDecl">The protocol declaration node.</param>
        private void RegisterProtocolType(ProtocolDecl protocolDecl)
        {
            // A retained foreign protocol is emitted as a C# interface in the module currently
            // being generated. Keep its Swift identity (for example Swift.AdditiveArithmetic),
            // but point the TypeRecord at the interface's physical C# owner. Recording the Swift
            // namespace instead would make downstream modules emit a bare runtime-protocol
            // name even though the generated interface lives in the overlay assembly.
            var @namespace = _namespacePatternResolver.ResolveNamespace(_module);

            // Protocol types are projected as interfaces in C#
            // Use "I" prefix for interface naming convention
            var csharpTypeIdentifier = NameProvider.GetInterfaceName(protocolDecl.Name, moduleName: _module);

            // Protocols with associated types or Self requirements generate generic C# interfaces
            // Mark them so we can skip them in generic constraints (can't use generic interfaces without type arguments)
            var flags = protocolDecl.AssociatedTypes.Count > 0
                ? TypeRecordFlags.HasAssociatedTypes
                : TypeRecordFlags.None;

            if (protocolDecl.HasSelfRequirement)
                flags |= TypeRecordFlags.HasSelfRequirement;

            // Detect Self (τ_0_0) usage in method parameter/return types.
            // When methods use τ_0_0, the interface emits AnyType for Self positions,
            // making the constraint unsatisfiable by concrete types.
            if (!protocolDecl.HasSelfRequirement && HasMethodSelfTypeParams(protocolDecl))
                flags |= TypeRecordFlags.HasMethodSelfTypeParams;

            // Protocols with no own instance members but inherited protocol requirements
            // won't get proxy classes emitted (ProtocolProxyEmitter skips them to avoid CS0535).
            // Mark them so existential return gates can reject them.
            var hasOwnInstanceMembers = protocolDecl.Properties.Any(p => !p.IsStatic) ||
                                         protocolDecl.Methods.Any(m => !m.IsConstructor && m.MethodType != MethodType.Static) ||
                                         protocolDecl.Subscripts.Any(s => !s.IsStatic);
            // InheritedRequirementsOnly is no longer set: the proxy emitter and C# interface
            // emitter now handle inherited protocol requirements (inherited method emission
            // + C# interface inheritance). Protocols with only inherited members get valid
            // proxies that implement the inherited interface members.

            // ClassBound semantically means "this protocol's existential is class-bound
            // (2-word `[classRef][witnessTable]` layout)". Class-boundedness inherits:
            // `protocol Child: Parent` where Parent is `: AnyObject` makes Child class-bound
            // even though `Child.IsClassBound` (parser's direct-AnyObject flag) is false.
            // Walk the inheritance chain so every consumer of the flag — proxy layout,
            // Swift→C# wrap factory, generic-bridge open-existential gate, cross-module XML —
            // sees the transitive answer.
            if (ProtocolIsClassBoundTransitive(protocolDecl))
                flags |= TypeRecordFlags.ClassBound;

            // @objc protocols carry the ObjC existential representation (single 8-byte object
            // pointer, no Swift witness table, no `…Mp` descriptor) even when also ClassBound.
            // Tracked so existential marshalling diverts them off the ClassExistentialContainer1
            // carrier — non-transitive: only a directly-declared @objc protocol has the ObjC
            // representation (a pure-Swift protocol refining an @objc one is a normal Swift
            // class existential with its own descriptor).
            if (protocolDecl.IsObjC)
                flags |= TypeRecordFlags.ObjCProtocol;
            if (protocolDecl.IsMarker)
                flags |= TypeRecordFlags.MarkerProtocol;

            // Check if this protocol inherits from Codable (Decodable/Encodable), either
            // directly or transitively through inherited protocols already in the type database.
            // Dependencies are processed before the main module, so cross-module inherited
            // protocols will already have their InheritsCodable flag set.
            if (ProtocolInheritsCodable(protocolDecl))
                flags |= TypeRecordFlags.InheritsCodable;

            var typeRecord = new TypeRecord
            {
                SwiftTypeName = protocolDecl.SwiftTypeName,
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName(@namespace, csharpTypeIdentifier),
                MetadataAccessor = string.Empty, // Protocols don't have direct metadata accessors
                Flags = flags,
                Kind = TypeRecordKind.Protocol,
                ProtocolDescriptorSymbol = ConvertProtocolTypeToDescriptorSymbol(protocolDecl.MangledName),
                ProtocolConformances = BuildInheritedProtocolConformances(protocolDecl.InheritedProtocols),
                // Total associated-type count drives constrained-existential projection: the
                // C# interface declares one type parameter per associated type, so a use
                // site `any P<X, Y>` against a 3-AT protocol must NOT project to
                // `IP<X, Y>` (arity mismatch). See ExistentialHandler.TryResolveExistentialGenericArgs.
                AssociatedTypeCount = protocolDecl.AssociatedTypes.Count,
                AvailabilityAnnotations = AvailabilityHelpers.MergeAvailabilityFromAncestors(
                    memberAnnotations: null, startDecl: protocolDecl),
            };

            if (!protocolDecl.IsSpiProtected)
                _moduleDatabase.Register(protocolDecl.SwiftTypeName, typeRecord, ConflictPolicy.Overwrite);
        }

        /// <summary>
        /// Converts a protocol type symbol (ABI JSON form, ending in 'P') to its
        /// protocol descriptor symbol (ending in 'Mp'). Strips exactly one terminal
        /// 'P' to avoid corrupting names that happen to contain multiple consecutive
        /// Ps (which TrimEnd('P') would mishandle).
        /// Verified via swift-demangle:
        ///   $s20SwiftBindingsTestLib8SummableP  (type)       -> $s20SwiftBindingsTestLib8SummableMp (descriptor)
        ///   $sSH                                (Hashable)   -> $sSHMp
        /// </summary>
        private static string? ConvertProtocolTypeToDescriptorSymbol(string? mangled)
        {
            if (string.IsNullOrEmpty(mangled))
                return null;
            return mangled.EndsWith('P') ? mangled[..^1] + "Mp" : mangled + "Mp";
        }

        /// <summary>
        /// Checks if a protocol inherits from Codable (Decodable/Encodable), either directly
        /// by name, transitively through intra-module ProtocolDecls, or via cross-module
        /// TypeRecord flags.
        /// </summary>
        private bool ProtocolIsClassBoundTransitive(ProtocolDecl protocolDecl)
        {
            return ProtocolIsClassBoundTransitiveRecursive(protocolDecl, new HashSet<string>(StringComparer.Ordinal));
        }

        private bool ProtocolIsClassBoundTransitiveRecursive(ProtocolDecl protocolDecl, HashSet<string> visited)
        {
            var qualifiedName = protocolDecl.SwiftTypeName?.ToString() ?? protocolDecl.Name;
            if (!visited.Add(qualifiedName))
                return false;

            if (protocolDecl.IsClassBound)
                return true;

            foreach (var inherited in protocolDecl.InheritedProtocols)
            {
                var name = inherited.Name;
                var dotIndex = name.LastIndexOf('.');
                var simpleName = dotIndex >= 0 ? name.Substring(dotIndex + 1) : name;
                var hasModuleQualifier = dotIndex >= 0;

                if (simpleName == "AnyObject")
                    return true;

                // Intra-module transitive check via _typeDecls (fully populated before
                // registration starts, so declaration order doesn't matter).
                // When the inherited reference is module-qualified, require an exact
                // qualified match — a bare-simple-name match could shadow the intended
                // cross-module parent if a local protocol happens to share the simple name.
                ProtocolDecl? intraModuleDecl = hasModuleQualifier
                    ? _typeDecls.Values
                        .OfType<ProtocolDecl>()
                        .FirstOrDefault(p =>
                            p.Name == name || p.SwiftTypeName?.ToString() == name)
                    : _typeDecls.Values
                        .OfType<ProtocolDecl>()
                        .FirstOrDefault(p => p.Name == simpleName);
                if (intraModuleDecl != null)
                {
                    if (ProtocolIsClassBoundTransitiveRecursive(intraModuleDecl, visited))
                        return true;
                    continue;
                }

                // Cross-module transitive check via type database. Dependencies are processed
                // first, so a cross-module parent's ClassBound flag is already set when the
                // main module is being parsed. Skip bare (non-module-qualified) names —
                // SwiftTypeName.FromModuleQualifiedName rejects them, and a bare name that
                // wasn't matched intra-module isn't reachable through the type database either.
                if (hasModuleQualifier)
                {
                    var inheritedSwiftName = SwiftTypeName.FromModuleQualifiedName(name);
                    if (_typeDatabase.TryGetTypeRecord(inheritedSwiftName, out var record) &&
                        record.Kind == TypeRecordKind.Protocol &&
                        record.Flags.HasFlag(TypeRecordFlags.ClassBound))
                        return true;
                    // A Swift-only Apple protocol no database records (Combine.ObservableObject).
                    if (AppleFrameworkRegistry.IsKnownClassBoundProtocol(name))
                        return true;
                }
            }
            return false;
        }

        private bool ProtocolInheritsCodable(ProtocolDecl protocolDecl)
        {
            return ProtocolInheritsCodableRecursive(protocolDecl, new HashSet<string>(StringComparer.Ordinal));
        }

        private bool ProtocolInheritsCodableRecursive(ProtocolDecl protocolDecl, HashSet<string> visited)
        {
            var qualifiedName = protocolDecl.SwiftTypeName?.ToString() ?? protocolDecl.Name;
            if (!visited.Add(qualifiedName))
                return false;

            foreach (var inherited in protocolDecl.InheritedProtocols)
            {
                var name = inherited.Name;
                var dotIndex = name.LastIndexOf('.');
                var simpleName = dotIndex >= 0 ? name.Substring(dotIndex + 1) : name;
                var hasModuleQualifier = dotIndex >= 0;

                // Direct Codable-family name match
                if (simpleName is "Decodable" or "Encodable" or "Codable")
                    return true;

                // Intra-module transitive check: look up the inherited protocol in
                // _typeDecls (fully populated before registration starts) so declaration
                // order doesn't matter. When the inherited reference is module-qualified,
                // require an exact qualified match — a bare-simple-name match could shadow
                // the intended cross-module parent if a local protocol shares the simple name.
                ProtocolDecl? intraModuleDecl = hasModuleQualifier
                    ? _typeDecls.Values
                        .OfType<ProtocolDecl>()
                        .FirstOrDefault(p =>
                            p.Name == name || p.SwiftTypeName?.ToString() == name)
                    : _typeDecls.Values
                        .OfType<ProtocolDecl>()
                        .FirstOrDefault(p => p.Name == simpleName);
                if (intraModuleDecl != null)
                {
                    if (ProtocolInheritsCodableRecursive(intraModuleDecl, visited))
                        return true;
                    continue; // Found in-module — no need for cross-module fallback
                }

                // Cross-module transitive check: look up inherited protocol's TypeRecord
                // in the type database. Dependencies are processed first, so their flags
                // are already set by the time the main module is processed. Skip bare
                // (non-module-qualified) names — SwiftTypeName.FromModuleQualifiedName
                // rejects them, and a bare name that wasn't matched intra-module isn't
                // reachable through the type database either.
                if (hasModuleQualifier)
                {
                    var inheritedSwiftName = SwiftTypeName.FromModuleQualifiedName(name);
                    if (_typeDatabase.TryGetTypeRecord(inheritedSwiftName, out var record) &&
                        record.Kind == TypeRecordKind.Protocol &&
                        record.Flags.HasFlag(TypeRecordFlags.InheritsCodable))
                        return true;
                }
            }
            return false;
        }

        /// <summary>
        /// Checks if any of the protocol's methods use τ_0_0 (Self) in parameter or return types.
        /// </summary>
        private static bool HasMethodSelfTypeParams(ProtocolDecl protocolDecl)
        {
            foreach (var method in protocolDecl.Methods)
            {
                if (method.IsConstructor || method.MethodType == MethodType.Static)
                    continue;
                foreach (var arg in method.CSSignature)
                {
                    if (TypeSpecContainsSelfParam(arg.SwiftTypeSpec))
                        return true;
                }
            }
            return false;
        }

        /// <summary>
        /// Recursively checks if a TypeSpec contains a reference to τ_0_0 (Self type param).
        /// </summary>
        private static bool TypeSpecContainsSelfParam(TypeSpec typeSpec)
        {
            if (typeSpec is NamedTypeSpec named)
            {
                if (named.Name == "τ_0_0")
                    return true;
                foreach (var gp in named.GenericParameters)
                {
                    if (TypeSpecContainsSelfParam(gp))
                        return true;
                }
            }
            else if (typeSpec is TupleTypeSpec tuple)
            {
                foreach (var elem in tuple.Elements)
                {
                    if (TypeSpecContainsSelfParam(elem))
                        return true;
                }
            }
            else if (typeSpec is ClosureTypeSpec closure)
            {
                if (TypeSpecContainsSelfParam(closure.ReturnType))
                    return true;
                foreach (var arg in closure.EachArgument())
                {
                    if (TypeSpecContainsSelfParam(arg))
                        return true;
                }
            }
            return false;
        }

    }
}
