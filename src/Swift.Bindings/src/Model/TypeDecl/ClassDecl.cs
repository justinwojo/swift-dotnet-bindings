// Copyright (c) Microsoft Corporation.
// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

namespace BindingsGeneration
{
    /// <summary>
    /// Represents a class declaration (includes Swift actors, which are reference types with isolation).
    /// </summary>
    public sealed record ClassDecl : TypeDecl
    {
        /// <summary>
        /// Protocol conformances.
        /// </summary>
        public required List<TypeConformance> Conformances { get; set; }

        /// <summary>
        /// Conformances to protocols declared in Objective-C, which <see cref="Conformances"/> does
        /// not carry (they have no Swift conformance descriptor). Entries read from a
        /// swiftinterface inheritance clause are candidates: emission keeps only those that
        /// resolve to an Objective-C protocol interface.
        /// </summary>
        public List<ObjCProtocolConformance> ObjCProtocolConformances { get; set; } = new();

        /// <summary>
        /// Whether this class declaration represents a Swift actor type.
        /// Actors are detected by their conformance to the Swift Actor protocol (s:ScA).
        /// </summary>
        public bool IsActor { get; set; }

        /// <summary>
        /// Whether this class is declared as 'final'.
        /// Final classes use direct dispatch for methods (bare symbols exported).
        /// Non-final classes use vtable dispatch (only Tj thunk symbols exported).
        /// </summary>
        public bool IsFinal { get; set; }

        /// <summary>
        /// Whether the class is declared <c>open</c>: the ABI descriptor's <c>isOpen</c>. Only an open
        /// class can be subclassed outside its module; a <c>public</c> class cannot, so none of its
        /// members can be overridden from outside the module. See <see cref="SwiftOverridability"/>.
        /// </summary>
        public bool IsOpen { get; set; }

        /// <summary>
        /// The USR (Unified Symbol Resolution) identifier of the direct superclass.
        /// Null for root classes. ObjC superclasses use "c:" prefix (e.g., "c:objc(cs)NSObject").
        /// Swift superclasses use "s:" prefix (e.g., "s:{len}{Module}{len}{ClassName}C").
        /// </summary>
        public string? SuperclassUsr { get; set; }

        /// <summary>
        /// Full superclass chain from direct parent to root (e.g., ["Module.DerivedClass", "Module.BaseClass"]).
        /// Each entry is a module-qualified Swift type name. Empty for root classes.
        /// </summary>
        public List<string> SuperclassNames { get; set; } = new();

        /// <summary>
        /// The module-qualified name of the direct superclass (first in chain), or null for root classes.
        /// </summary>
        public string? DirectSuperclassName => SuperclassNames.Count > 0 ? SuperclassNames[0] : null;

        /// <summary>
        /// Whether this class inherits convenience initializers from its superclass.
        /// </summary>
        public bool InheritsConvenienceInitializers { get; set; }

        /// <summary>
        /// Whether this class has missing designated initializers (hidden from Swift callers).
        /// </summary>
        public bool HasMissingDesignatedInitializers { get; set; }

        /// <summary>
        /// The resolved superclass ClassDecl, or null for root classes and classes with external
        /// (cross-module/ObjC) bases. Set during hierarchy resolution in ModuleProcessor.
        /// </summary>
        public ClassDecl? ResolvedSuperclass { get; set; }

        /// <summary>
        /// Whether this class has a resolved in-module superclass.
        /// </summary>
        public bool HasResolvedSuperclass => ResolvedSuperclass != null;

        /// <summary>
        /// Whether this class has a superclass that could not be resolved within the current module
        /// (cross-module or ObjC base class).
        /// </summary>
        public bool HasExternalSuperclass => DirectSuperclassName != null && ResolvedSuperclass == null;

        /// <summary>
        /// Whether the direct superclass is an Objective-C class (USR starts with "c:").
        /// </summary>
        public bool HasObjCSuperclass => SuperclassUsr?.StartsWith("c:") == true;

        /// <summary>
        /// Whether this class is rooted in an ObjC type hierarchy (directly or transitively).
        /// Set by ModuleProcessor after hierarchy resolution via fixed-point computation.
        /// </summary>
        public bool IsObjCRooted { get; set; }

        /// <summary>
        /// The TypeRecord for a cross-module Swift superclass — the parent class lives in another
        /// module's TypeDatabase rather than the current module's <c>_typeDecls</c>. Populated by
        /// <c>ResolveClassHierarchy</c> when <c>DirectSuperclassName</c> resolves to a Swift Class
        /// TypeRecord in the global type database (a parent module processed earlier in the same
        /// run). Null when: root class, <c>ResolvedSuperclass</c> is non-null (same-module), or the
        /// parent is ObjC-bridged (handled by the existing ObjC-boundary path).
        /// </summary>
        public TypeRecord? CrossModuleSuperclassRecord { get; set; }

        /// <summary>
        /// The C# type name of the cross-module Swift superclass, namespace-qualified
        /// (e.g. "RealityFoundation.Entity"). Captured at hierarchy-resolution time so emitters
        /// don't need to re-query the type database. Null in the same conditions as
        /// <see cref="CrossModuleSuperclassRecord"/>.
        /// </summary>
        public string? CrossModuleSuperclassCSharpName { get; set; }

        /// <summary>
        /// Whether this class derives from a Swift class in another module. Distinct from
        /// <see cref="HasObjCSuperclass"/> (which fires for ObjC-bridged parents only) and
        /// <see cref="HasResolvedSuperclass"/> (same-module Swift parents only). The C# emitter
        /// uses this to decide whether to emit <c>: ParentModule.Parent</c> in the inheritance
        /// list and to suppress the duplicate <c>_handle</c>/<c>Dispose</c> emission.
        /// </summary>
        public bool HasCrossModuleSwiftSuperclass => CrossModuleSuperclassRecord != null;

        /// <summary>
        /// Whether <c>WriteGetTypeMetadata</c> emitted an instance-level
        /// <c>PInvoke_getMetadata</c> P/Invoke on this class's body. False when the class's
        /// type-metadata accessor was hosted by a generic <c>PInvokeHelperContext</c> (the
        /// helper class declares the P/Invoke instead of the class itself), so derived
        /// classes know there is no inherited member to shadow with the C# <c>new</c>
        /// modifier and avoid emitting CS0109. Set during emission; consumed by
        /// <see cref="HasMetadataPInvokeInResolvedAncestors"/> on derived classes.
        /// </summary>
        public bool EmittedMetadataPInvoke { get; set; }
    }
}
