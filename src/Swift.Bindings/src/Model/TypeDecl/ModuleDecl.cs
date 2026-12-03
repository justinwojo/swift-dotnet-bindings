// Copyright (c) Microsoft Corporation.
// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

namespace BindingsGeneration
{
    /// <summary>
    /// Represents a module declaration.
    /// </summary>
    public sealed record ModuleDecl : BaseDecl
    {
        /// <summary>
        /// Exported symbols from the library's TBD file.
        /// Used by emitters to detect P/Invoke entry points that will fail at runtime.
        /// Null when no TBD was provided.
        /// </summary>
        public HashSet<string>? ExportedSymbols { get; set; }

        /// <summary>
        /// Conformances the OS symbol inventory's OS does not ship on a type it does ship, keyed by the
        /// conformance descriptor symbol, with the floor <see cref="OsSymbolFloorInference"/> inferred
        /// (merged with the type's own). The module initializer resolves a conformance's witness table
        /// only above this floor.
        /// </summary>
        public Dictionary<string, IReadOnlyList<AvailabilityAnnotation>> InferredConformanceFloors { get; } = new(StringComparer.Ordinal);

        /// <summary>
        /// Module-internal type names (short and module-qualified forms) collected by
        /// <c>Program.CollectInternalTypeNames</c> and merged with underscore-suppressed
        /// names. Read by emission-time gates (e.g.
        /// <see cref="MemberValidationPipeline"/> via
        /// <c>InternalTypeReferenceWalker</c>) to skip members whose signatures reach
        /// <c>@usableFromInline internal</c> or otherwise-suppressed types — Swift
        /// would refuse to compile a public wrapper that exposes them. Null until
        /// <c>Program.cs</c> populates it after parsing. Set, not init: the underscore
        /// merge runs after the initial assignment.
        /// </summary>
        public HashSet<string>? InternalTypeNames { get; set; }

        /// <summary>
        /// Each declaration of one of the module's types that names conformances, keyed by the type's
        /// path below the module (<c>"Outer.Inner"</c>), with the condition it attaches
        /// (<see cref="SwiftInterfaceFacts.ConformanceClauses"/>). Read by
        /// <c>EquatableConformanceHelper</c> to prove a generic type's conformance unconditional,
        /// which the ABI descriptor cannot show. Null when no swiftinterface was read.
        /// </summary>
        public IReadOnlyDictionary<string, List<ConformanceClause>>? ConformanceClauses { get; set; }

        /// <summary>
        /// The module's properties.
        /// </summary>
        public required List<PropertyDecl> Properties { get; set; }

        /// <summary>
        /// The module's methods.
        /// </summary>
        public required List<MethodDecl> Methods { get; set; }

        /// <summary>
        /// The module's type declarations.
        /// </summary>
        public required List<TypeDecl> Types { get; set; }

        // <summary>
        // The module's `using` dependencies.
        // </summary>
        public required List<string> Dependencies { get; set; }

        // <summary>
        // The module's protocols.
        // </summary>
        public required List<ProtocolDecl> Protocols { get; set; }

        /// <summary>
        /// Operator functions declared at module level (<c>public func &amp;&amp; (…)</c>), kept so they can
        /// be reported: no emission path binds them.
        /// </summary>
        public List<OperatorDecl> Operators { get; set; } = new();

        /// <summary>
        /// Module names from --framework-dependency that need `import` in the Swift wrapper.
        /// Distinct from <see cref="Dependencies"/> which is ABI-derived and filtered through
        /// <see cref="AppleFrameworkRegistry.IsWrapperImportableModule"/>.
        /// </summary>
        public List<string> DependencyModuleNames { get; set; } = new();

        /// <summary>
        /// Path to the bound module's <c>.swiftinterface</c> file (private preferred, falling back
        /// to public). Read by <c>ModuleHandler.EmitSwiftImports</c> to intersect
        /// <see cref="DependencyModuleNames"/> with the bound module's actual textual imports —
        /// suppresses spurious wrapper-side <c>import</c> lines for siblings the bound source
        /// never references (e.g., C++-only utility or RPC modules that swiftc
        /// can't load anyway). Null when the swiftinterface is unavailable (direct mode without
        /// <c>-s/--swiftinterface</c>, apple-framework-mode unit tests, etc.); in that case the
        /// emitter falls back to the legacy unfiltered behavior.
        /// </summary>
        public string? SwiftInterfacePath { get; set; }

        /// <summary>
        /// TypeWitness mappings extracted from ABI JSON conformance entries.
        /// Maps (conformingType, protocol, associatedTypeName) → concrete TypeSpec.
        /// Populated by SwiftABIParser during HandleConformance.
        /// </summary>
        public ConformanceGraph ConformanceGraph { get; set; } = new();

        /// <summary>
        /// Conformances this module declares to its own protocols on a foreign type the parser keeps
        /// no declaration for (<c>extension String: P</c>: a standard-library struct that is not a
        /// trivial value, so the extension members on it are not bound). The conformance is still
        /// the module's own, so the concrete-specialization engine indexes it beside those of the
        /// module's types.
        /// </summary>
        public List<TypeConformance> ForeignTypeConformances { get; } = new();

        /// <summary>
        /// ProtocolDecls parsed from <c>--framework-dependency</c> modules, keyed by the
        /// dependency module's name. Lets the bound module's EveryProtocol emission reach
        /// the full member list of cross-module parent protocols when the bound module's
        /// own protocols inherit across the module boundary
        /// (justinwojo/swift-dotnet-bindings#40 cross-module variant). Empty when the
        /// generator was invoked without dependency parsing or when dependency parses
        /// produced no protocols.
        /// </summary>
        public Dictionary<string, List<ProtocolDecl>> DependencyProtocols { get; set; } = new();

        /// <summary>
        /// The declaration kind (<c>Class</c>, <c>Struct</c>, <c>Enum</c>, <c>Protocol</c>) of every
        /// other module's type this module's ABI dump mentions as a type declaration, keyed by its
        /// module-qualified name (<c>Foundation.AttributeScopes</c> → <c>Enum</c>). The digester writes
        /// such a node for each foreign type the module extends, so this is the compiler's own word on
        /// what an extended foreign type is, independent of which module it lives in. Populated by
        /// <c>SwiftABIParser</c> before any of its re-export gates drop the node.
        /// </summary>
        public Dictionary<string, string> ForeignTypeDeclKinds { get; } = new(StringComparer.Ordinal);

        /// <summary>
        /// The module-qualified names of the foreign types in <see cref="ForeignTypeDeclKinds"/> that are
        /// declared in Objective-C or C rather than Swift (their identity is a Clang USR), such as an
        /// <c>NS_ENUM</c> the module extends. Lets a report row name such a receiver for what it is.
        /// </summary>
        public HashSet<string> ForeignClangDeclaredTypes { get; } = new(StringComparer.Ordinal);

        /// <summary>
        /// The module-qualified names of this module's own Objective-C classes (the Objective-C half of a
        /// mixed framework) that its Swift half extends. Such a class has no Swift declaration to bind
        /// members onto: the companion binding projects it, and the Swift extension members on it are
        /// bound through the foreign-extension path as C# extension methods, exactly like members added
        /// to another module's Objective-C class. Populated by <c>SwiftABIParser</c>.
        /// </summary>
        public HashSet<string> OwnObjCClassExtensionReceivers { get; } = new(StringComparer.Ordinal);

        /// <summary>
        /// Declarations this module adds to another module's type that the parser could not keep,
        /// because it dropped the foreign receiver that hosts them (an enum receiver, a non-frozen or
        /// non-trivial struct receiver, a re-exported receiver, or a receiver the binder faulted on).
        /// The parser runs long before the report session the emitter writes, so it parks each one
        /// here and the emitter publishes it as a skip row once emission settles
        /// (<c>ForeignTypeExtensionEmitter.RepublishWithdrawals</c>). Without this a member the
        /// interface declares would vanish from the binding with nothing in the report to say so.
        /// </summary>
        public List<UnboundForeignReceiverMember> UnboundForeignReceiverMembers { get; } = new();

        /// <summary>
        /// Declarations of this module the parser dropped because binding them threw (SWIFTBIND145):
        /// a parse fault or a declaration shape no binder implements. The parser runs before the
        /// report session exists, so it parks each one here and <c>ReportCollector.Start</c> publishes
        /// it as a skip row and counts it in the coverage totals. Without this a dropped declaration
        /// would appear only in the artifact manifest's ingestion ledger, absent from the skip report,
        /// the coverage denominator and the API surface.
        /// </summary>
        public List<IngestDroppedDeclaration> IngestDroppedDeclarations { get; } = new();

        /// <summary>
        /// Types of this module the Swift compiler synthesizes on importing a C declaration (the
        /// error struct over an NS_ERROR_ENUM), which the parser skips because the framework exports
        /// nothing to bind. The parser runs before the report session exists, so it parks each one
        /// here and <c>ReportCollector.Start</c> publishes it as a skip row and counts it in the
        /// coverage totals: a Swift client sees the type, so the binding has to say why it does not.
        /// </summary>
        public List<ClangImporterSynthesizedTypeSkip> ClangImporterSynthesizedTypes { get; } = new();
    }

    /// <summary>
    /// One type of the module being bound that the Swift compiler synthesizes from a C declaration.
    /// </summary>
    /// <param name="ContainingTypeQualifiedName">The declaring type, module-qualified, or null for a
    /// module-scope type.</param>
    /// <param name="Name">The type's Swift name.</param>
    /// <param name="Usr">The Clang USR of the C declaration it was synthesized from
    /// (<c>c:@E@…</c> for an NS_ERROR_ENUM), which is the type's only identity in the ABI.</param>
    public sealed record ClangImporterSynthesizedTypeSkip(
        string? ContainingTypeQualifiedName,
        string Name,
        string Usr)
    {
        /// <summary>The skip-row details: what the type is and why nothing of it can be bound.</summary>
        public string Details
        {
            get
            {
                var at = Usr.LastIndexOf('@');
                var source = at >= 0 && at < Usr.Length - 1 ? Usr[(at + 1)..] : Usr;
                return $"'{Name}' is synthesized by the Swift compiler from the C declaration '{source}' "
                    + "in each client that uses it. The framework exports no metadata or member symbols "
                    + "for it and its public interface does not declare it, so there is nothing to bind. "
                    + $"'{source}' itself is part of the module's Objective-C surface.";
            }
        }
    }

    /// <summary>
    /// One declaration of the module being bound that the parser dropped because binding it threw.
    /// </summary>
    /// <param name="ContainingTypeQualifiedName">The declaring type, module-qualified, or null for a
    /// module-scope declaration.</param>
    /// <param name="Kind">What the declaration is; a type is <see cref="BindingItemKind.Type"/>.</param>
    /// <param name="Name">The declaration's own name.</param>
    /// <param name="Cause">Why it was dropped (<see cref="IngestionCause.ParseFault"/> or
    /// <see cref="IngestionCause.UnhandledDeclaration"/>).</param>
    /// <param name="Fault">The message of the fault the binder threw.</param>
    /// <param name="Symbol">The declaration's mangled name (or USR), which keeps overloads sharing
    /// <paramref name="Name"/> on separate rows.</param>
    /// <param name="PrintedName">The declaration's name with its argument labels as the ABI prints it,
    /// or null when the node had none.</param>
    /// <param name="DroppedWithType">For a member or nested type of a dropped type, which went with it,
    /// that dropped type, module-qualified; null for the declaration the binder threw on.</param>
    /// <param name="CountsTowardTotals">Whether the coverage totals would count this declaration on a
    /// parsed type; false for a subscript of a type that is not a protocol, which the totals never
    /// count.</param>
    public sealed record IngestDroppedDeclaration(
        string? ContainingTypeQualifiedName,
        BindingItemKind Kind,
        string Name,
        IngestionCause Cause,
        string Fault,
        string? Symbol = null,
        string? PrintedName = null,
        string? DroppedWithType = null,
        bool CountsTowardTotals = true)
    {
        /// <summary>The diagnostic every ingestion drop is reported under.</summary>
        public const string DiagnosticId = "SWIFTBIND145";

        /// <summary>The skip-row details: the code, the cause, the declaration as printed and the fault.</summary>
        public string Details
        {
            get
            {
                var what = Cause == IngestionCause.UnhandledDeclaration
                    ? "the parser has no binder for this declaration shape"
                    : "binding this declaration threw during ingestion";
                var printed = string.IsNullOrEmpty(PrintedName) ? Name : PrintedName;
                var dropped = DroppedWithType is null
                    ? $"'{printed}' was dropped at ingestion: {what} ({Fault})."
                    : $"'{printed}' was dropped at ingestion with its declaring type '{DroppedWithType}' ("
                      + (Cause == IngestionCause.UnhandledDeclaration
                          ? "the parser has no binder for that type's shape"
                          : "binding that type threw")
                      + $": {Fault}).";
                return $"{DiagnosticId}: {dropped} "
                    + "This is a generator defect; the declaration is not part of the binding.";
            }
        }
    }

    /// <summary>
    /// One declaration of the module being bound that lives on a foreign receiver the parser dropped.
    /// </summary>
    /// <param name="ForeignTypeQualifiedName">The receiver, module-qualified (<c>Foundation.AttributeScopes</c>).</param>
    /// <param name="Kind">What the declaration is; a nested type is <see cref="BindingItemKind.Type"/>.</param>
    /// <param name="Name">The declaration's own name.</param>
    /// <param name="Details">Why the receiver, and with it this declaration, was not bound.</param>
    /// <param name="Symbol">The declaration's mangled name, which keeps overloads sharing
    /// <paramref name="Name"/> on separate rows.</param>
    /// <param name="PrintedName">The declaration's name with its argument labels as the ABI prints it
    /// (<c>describe(with:)</c>), or null when the parser had none. Tells overloads of one name apart.</param>
    /// <param name="IsStatic">Whether the declaration is static (or a class member), or null when unknown.</param>
    /// <param name="ParameterTypes">The declaration's parameter types as the ABI prints them, or null
    /// for a declaration without parameters (a property, a type). With <paramref name="ReturnType"/>,
    /// tells apart overloads that share their labels.</param>
    /// <param name="ReturnType">The declaration's result type as the ABI prints it, or null for an
    /// initializer or a declaration without one.</param>
    /// <param name="IsPublic">Whether the declaration is part of the module's public surface (not
    /// <c>@usableFromInline</c> internal or SPI). Only a public declaration is a member an interface
    /// declaration can be.</param>
    /// <param name="IsAsync">Whether a method is async, read from its symbol, or null when unknown or not
    /// a method. Swift overloads on it.</param>
    /// <param name="DroppedAtIngestion">Why the receiver was dropped when binding it threw during
    /// ingestion (SWIFTBIND145), which takes this declaration with it; null when the declaration is
    /// parked for another reason.</param>
    public sealed record UnboundForeignReceiverMember(
        string ForeignTypeQualifiedName,
        BindingItemKind Kind,
        string Name,
        string Details,
        string? Symbol = null,
        string? PrintedName = null,
        bool? IsStatic = null,
        IReadOnlyList<string>? ParameterTypes = null,
        string? ReturnType = null,
        bool IsPublic = true,
        bool? IsAsync = null,
        IngestionCause? DroppedAtIngestion = null)
    {
        /// <summary>What tells this declaration apart from overloads of its shape, or null when it has no parameters.</summary>
        internal OverloadSignature? Signature => ParameterTypes is null
            ? null
            : ForeignOverloadPairing.ListedSignature(
                Kind == BindingItemKind.Subscript ? CarriedReceiverRows.LabelsOf(PrintedName) : null, ParameterTypes, ReturnType);

        /// <summary>
        /// Whether this parked declaration has the shape of the interface member <paramref name="name"/>:
        /// same kind, name and receiver, and, where the parser recorded them, the same labels and
        /// staticness. Overloads of one shape are told apart by their types
        /// (<see cref="ForeignOverloadPairing"/>).
        /// </summary>
        public bool Describes(string foreignTypeQualifiedName, BindingItemKind kind, string name, string? printedName, bool isStatic)
            => Kind == kind
                && string.Equals(Name, name, StringComparison.Ordinal)
                && string.Equals(ForeignTypeQualifiedName, foreignTypeQualifiedName, StringComparison.Ordinal)
                && (string.IsNullOrEmpty(PrintedName) || string.IsNullOrEmpty(printedName)
                    || string.Equals(PrintedName, printedName, StringComparison.Ordinal))
                && (IsStatic is null || IsStatic == isStatic);
    }
}
