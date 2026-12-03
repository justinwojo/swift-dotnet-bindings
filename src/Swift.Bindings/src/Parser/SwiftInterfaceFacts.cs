// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;

namespace BindingsGeneration
{
    /// <summary>
    /// Immutable aggregate of every supplementary fact
    /// <see cref="SwiftSyntaxInterfaceFactsProducer"/> extracts from a public swiftinterface
    /// and feeds into <see cref="SwiftABIParser"/>. Replaces 21 individually-threaded nullable
    /// side-channel maps with one drift-loud hand-off: every field is a <c>required</c> init
    /// property, so adding one without also updating <see cref="Empty"/> and the
    /// producer/consumer call sites is a compile error, not a silent miss.
    /// <para/>
    /// Collection contents inherit the mutability profile of the existing pre-aggregator code;
    /// the record itself is the immutable surface.
    /// </summary>
    public sealed record SwiftInterfaceFacts
    {
        /// <summary>"TypeName.printedName" keys for ABI-visible members that are actually
        /// internal in the swiftinterface (e.g., @inlinable internal). Detected when the
        /// member is absent from the public swiftinterface but present in ABI JSON.</summary>
        public required HashSet<string> InternalMemberKeys { get; init; }

        /// <summary>"TypeName.printedName" keys (or bare printedName for free functions) for
        /// every public member discovered in the swiftinterface — used to flip undeclared
        /// members to internal via negative-space detection.</summary>
        public required HashSet<string> PublicMemberNames { get; init; }

        /// <summary>Per-member internal parameter names. Key: "QualifiedType.printedName" or
        /// bare printedName. Value: index-aligned list of internal names. Drives meaningful
        /// C# parameter identifiers instead of <c>arg0</c>/<c>arg1</c>.</summary>
        public required Dictionary<string, List<string>> ParameterNames { get; init; }

        /// <summary>Per-member typed-throws error type. Key: "QualifiedType.printedName" or
        /// bare printedName, with |normalizedParamSignature for overloads. Full nested owner
        /// paths are preserved; ambiguous refinements are absent. Value: Swift error type
        /// (e.g., "SwiftBindingsTestLib.ParseError").</summary>
        public required Dictionary<string, string> TypedThrowsErrors { get; init; }

        /// <summary>Initializers declared <c>init!</c>, keyed like <see cref="TypedThrowsErrors"/>:
        /// "QualifiedType.init(labels:)", with |normalizedParamSignature when overloads share the
        /// printed name. A signature whose overloads disagree (<c>init?</c> beside <c>init!</c>) is
        /// absent. The ABI descriptor prints <c>init?</c> and <c>init!</c> alike.</summary>
        public required HashSet<string> ImplicitlyUnwrappedInitializers { get; init; }

        /// <summary>Classes and class members the interface declares <c>open</c>, the only ones code
        /// outside the module may subclass or override. Keys drop the module component: a class's
        /// type path ("Outer.Inner"); a method "Owner.name(labels:)" ("static "-prefixed for a type
        /// member), with |normalizedParamSignature when the overloads of one printed name disagree;
        /// a property "Owner.name"; a subscript "Owner.subscript(labels:)". Empty when no interface
        /// was read, so a member is open only when the interface says so: the ABI descriptor's
        /// <c>isOpen</c> also marks plain <c>public</c> members of an open class.</summary>
        public required HashSet<string> OpenDeclarations { get; init; }

        /// <summary>Per-enum-case associated-value labels. Key: "TypeName.caseName"
        /// (e.g., "Shape.circle"). Value: list of labels with <c>null</c> entries for
        /// unlabeled associated values.</summary>
        public required Dictionary<string, List<string?>> EnumCaseLabels { get; init; }

        /// <summary>String-typed enum raw values. Key: "TypeName.caseName"
        /// (e.g., "HttpMethod.get"). Value: literal raw string (e.g., "GET").</summary>
        public required Dictionary<string, string> EnumCaseRawValues { get; init; }

        /// <summary>Set of dot-qualified public type names from the swiftinterface. Types
        /// not in this set (when the set is non-empty) are internal to the module. Also used
        /// as keep-override for underscore-prefixed type suppression.</summary>
        public required HashSet<string> PublicTypeNames { get; init; }

        /// <summary>Qualified type paths for types annotated <c>@MainActor</c>.</summary>
        public required HashSet<string> MainActorTypes { get; init; }

        /// <summary>Qualified type paths for types declared with the <c>actor</c>
        /// keyword.</summary>
        public required HashSet<string> CustomActorTypes { get; init; }

        /// <summary>Qualified type path → matched custom-global-actor short name
        /// (e.g., <c>"TypeName" → "CustomActorName"</c> for
        /// <c>@CustomActorName class TypeName</c>). Distinct from
        /// <see cref="CustomActorTypes"/>, which holds the <c>actor X { }</c> keyword form.
        /// Drives <c>TypeDecl.CustomActorIsolatorName</c> and SWIFTBIND022 diagnostics.
        /// </summary>
        public required Dictionary<string, string> CustomActorIsolatorMap { get; init; }

        /// <summary>"TypeName.memberName" keys for actor-isolated members (both
        /// <c>@MainActor</c> and custom actors). The three isolation sets share one key shape: a
        /// type's own member is prefixed <c>static </c>, a free function is its bare printedName, and
        /// an overload family whose declarations disagree is refined by parameter signature
        /// (<c>key|*</c>, <c>key|&lt;sig&gt;</c>, <c>key|!&lt;sig&gt;</c>), read through
        /// <c>SwiftABIParser.HasIsolationFact</c>.</summary>
        public required HashSet<string> ActorIsolatedMembers { get; init; }

        /// <summary>"TypeName.memberName" keys for <c>@MainActor</c>-isolated members only
        /// — strict subset of <see cref="ActorIsolatedMembers"/>. Used to distinguish
        /// <c>@MainActor</c> from custom-actor isolation when populating
        /// <c>IsMainActorIsolated</c>.</summary>
        public required HashSet<string> MainActorIsolatedMembers { get; init; }

        /// <summary>"TypeName.memberName" keys for <c>nonisolated</c> members.</summary>
        public required HashSet<string> NonisolatedMembers { get; init; }

        /// <summary>Marker-protocol conformances harvested from the swiftinterface.
        /// Key: protocol name. Value: list of conforming type names. Consumed by
        /// <c>StringEmitter</c>'s marker-protocol overload emitter — not by the parser
        /// itself — but lives here because the producer is the same swiftinterface pass.
        /// </summary>
        public required Dictionary<string, List<string>> MarkerProtocolConformances { get; init; }

        /// <summary>Per-decl <c>@available</c> annotations. Key: qualified type path or
        /// "TypePath.printedName". Value: list of platform/version annotations.</summary>
        public required Dictionary<string, List<AvailabilityAnnotation>> AvailabilityAnnotations { get; init; }

        /// <summary>Per-method default-parameter expressions. Key: "QualifiedType.printedName".
        /// Value: index-aligned list of raw Swift default expressions (<c>null</c> entries
        /// for parameters without a default).</summary>
        public required Dictionary<string, List<string?>> DefaultParameterValues { get; init; }

        /// <summary>Per-method <c>@autoclosure</c> parameter flags.
        /// Key: "QualifiedType.printedName". Value: index-aligned list of booleans.</summary>
        public required Dictionary<string, List<bool>> AutoclosureParameters { get; init; }

        /// <summary>Per-method <c>_const</c> (compile-time-constant) parameter flags.
        /// Key: "QualifiedType.printedName" or bare printedName for free functions.
        /// Value: index-aligned list of booleans — <c>true</c> for parameters declared with
        /// the <c>_const</c> modifier in the swiftinterface (e.g.,
        /// <c>init(min: _const Swift.Int, max: _const Swift.Int)</c>). The ABI JSON strips
        /// the annotation; the swiftinterface is the only source. Wrapper emitters reject
        /// any member with a <c>_const</c> parameter because the @_cdecl boundary passes
        /// runtime values and Swift would reject the call with
        /// "expect a compile-time constant literal".</summary>
        public required Dictionary<string, List<bool>> ConstLiteralParameters { get; init; }

        /// <summary>Per-parameter closure type-level attributes (<c>@MainActor</c>,
        /// <c>@Sendable</c>) on protocol requirements. Key: "TypeName.member(labels:)".
        /// Value: index-aligned with parameters; each entry is the list of normalized
        /// attribute names (e.g. <c>["MainActor", "Sendable"]</c>) carried by that
        /// parameter's closure type, empty for params without such attributes. ABI JSON
        /// strips these attributes; the swiftinterface is the only source. Consumed by
        /// <c>SwiftABIParser.ApplyMemberClosureAttributeFlags</c> so the synthesized
        /// <c>extension EveryProtocol: SomeProtocol</c> conformance reproduces the
        /// requirement's exact closure type and compiles.</summary>
        public required Dictionary<string, List<List<string>>> ClosureParameterAttributes { get; init; }

        /// <summary>Qualified type path → explicit Objective-C runtime name declared via
        /// <c>@objc(CustomName)</c> in the swiftinterface (e.g.
        /// <c>"Outer.Widget" → "MOSWidget"</c>). Only types with an explicit custom name appear;
        /// a type with bare <c>@objc</c> (or no <c>@objc</c>) is absent because its ObjC runtime
        /// name equals its Swift name. The ABI JSON keeps the <c>$s…</c> mangled name and strips
        /// the selector argument, so the swiftinterface is the only source. Applied to
        /// <see cref="TypeDecl.ObjCRuntimeName"/> by <c>SwiftABIParser.ApplyObjCRuntimeName</c> and
        /// consumed by the <c>swift-types.json</c> ownership manifest (Finding 23).</summary>
        public required Dictionary<string, string> ObjCRuntimeNames { get; init; }

        /// <summary>Inheritance-clause entries of each class declaration and extension, keyed by
        /// qualified type path (module stripped, e.g. <c>"Outer.Inner"</c>), each entry spelled as
        /// a dotted name (<c>"Foundation.NSCopying"</c>). The ABI descriptor a compiled framework
        /// ships omits conformances to protocols declared in Objective-C, so this is the only
        /// record of them; <c>SwiftABIParser.ApplyObjCProtocolConformances</c> reads it.</summary>
        public required Dictionary<string, List<string>> ClassInheritedTypes { get; init; }

        /// <summary>Each declaration of a type that names conformances, keyed by qualified type path
        /// (module stripped, e.g. <c>"Outer.Inner"</c>): the type's own inheritance clause and each
        /// extension's, with the condition the extension attaches (its generic arguments and
        /// <c>where</c> clause; empty for none). The ABI descriptor lists a generic type's
        /// conformances without their where-clauses, so this is the only record of whether one
        /// holds for every generic argument; <c>EquatableConformanceHelper</c> reads it through
        /// <see cref="ModuleDecl.ConformanceClauses"/>. Empty when no interface was read.</summary>
        public required Dictionary<string, List<ConformanceClause>> ConformanceClauses { get; init; }

        /// <summary>Subscript external labels. Key: "TypeName.subscript(label1:label2:)"
        /// (e.g., "AES.subscript(bitAt:)"). Value: list of external labels (e.g.,
        /// <c>["bitAt"]</c>).</summary>
        public required Dictionary<string, List<string>> SubscriptLabels { get; init; }

        /// <summary>"TypeName.printedName" keys for members with variadic parameters.
        /// ABI JSON represents variadics as <c>Array&lt;T&gt;</c>, so this set is the only
        /// way to recover <c>T...</c> for <c>@_cdecl</c> wrapper emission.</summary>
        public required HashSet<string> VariadicMembers { get; init; }

        /// <summary>Fully-qualified keys ("Outer.Inner.propertyName", module prefix stripped;
        /// bare name for a module-level property) of properties whose <c>get</c> accessor
        /// carries the <c>async</c> effect specifier — <c>{ get async }</c> and
        /// <c>{ get async throws }</c> alike.
        /// <para/>
        /// This is the swiftinterface-side oracle for accessor async-ness, and it is the ONLY
        /// one that does not depend on the TBD. The ABI JSON marks accessor nodes with
        /// <c>throwing</c> but carries no async flag, and an async accessor's mangled name has
        /// no <c>Ya</c> marker (it is a plain <c>…vg</c>), so the alternative evidence is a
        /// sibling <c>{getter}Tu</c> / <c>{getter}TjTu</c> symbol in the <c>.tbd</c>. The
        /// consumer ORs the two, because either alone can be wrong in a way the other catches:
        /// a TBD whose symbol set is empty or belongs to a re-exported library loses every
        /// async accessor, and a swiftinterface that never reached the host (or whose type path
        /// is not reproducible) loses the fact. Key shape is the same full-chain type path
        /// <see cref="VariadicMembers"/> uses, but every component is spelled as SWIFT source
        /// spells it — backticks unescaped, and no C#-keyword escaping (Swift's <c>event</c>
        /// stays <c>event</c>, never the <c>_event</c> the type decl is stored under). A type-level
        /// (<c>static</c>/<c>class</c>) property's key carries a <c>"static "</c> prefix, since a
        /// type may declare a static and an instance property of the same name and only one of
        /// the two getters may be async.</summary>
        public required HashSet<string> AsyncAccessorMembers { get; init; }

        /// <summary>Protocol names whose methods carry <c>@convention(c)</c> or
        /// <c>@convention(block)</c> closure parameters. Detected from swiftinterface
        /// because ABI JSON lacks convention attributes on <c>TypeFunc</c> nodes.</summary>
        public required HashSet<string> ConventionCProtocols { get; init; }

        /// <summary>Protocol name → set of underscore-prefixed requirement names declared
        /// in the swiftinterface body but lacking any same-module extension default.
        /// Drives <c>HasUnsatisfiedHiddenRequirements</c> on protocols whose witness can
        /// never be satisfied from generated code (e.g.
        /// <c>RealityFoundation.MaterialFunction.__linkSPI</c>).</summary>
        public required Dictionary<string, HashSet<string>> HiddenRequirementProtocols { get; init; }

        /// <summary>Best-effort source positions for entries in <see cref="MainActorTypes"/>.
        /// Key matches the entry in <see cref="MainActorTypes"/>; missing keys mean the parser
        /// could not attribute the fact to a specific match offset — callers should treat
        /// that as <c>null</c> rather than fabricating a position.</summary>
        public required Dictionary<string, SourcePosition> MainActorTypePositions { get; init; }

        /// <summary>Best-effort source positions for entries in
        /// <see cref="AvailabilityAnnotations"/>. Key matches the dictionary key in
        /// <see cref="AvailabilityAnnotations"/> (qualified type path or
        /// "TypePath.printedName"); missing keys mean no position was extractable.</summary>
        public required Dictionary<string, SourcePosition> AvailabilityAnnotationPositions { get; init; }

        /// <summary>Best-effort source positions for entries in
        /// <see cref="ConventionCProtocols"/>. Key matches the protocol name; the position
        /// points at the protocol declaration line that triggered the convention-c
        /// detection. Missing keys mean no position was extractable.</summary>
        public required Dictionary<string, SourcePosition> ConventionCProtocolPositions { get; init; }

        /// <summary>Names of every <c>public</c> / <c>open</c> protocol declared in this
        /// module's swiftinterface. Unqualified (e.g., "ProtocolName"). Drives same-module
        /// protocol-extension classification in
        /// <see cref="ResolveForeignExtensions"/> and <see cref="ProtocolExtensionMethods"/>.
        /// </summary>
        public required HashSet<string> ProtocolNames { get; init; }

        /// <summary>Per-protocol direct-extension members keyed by the verbatim extension
        /// target (e.g. "Mod.MyProto" or unqualified "MyProto"). Each member is a default
        /// implementation provided in an <c>extension MyProto { ... }</c> block. Direct
        /// members only — declarations inside nested types within the extension body
        /// are excluded.</summary>
        public required Dictionary<string, List<ProtocolExtensionMethodDecl>> ProtocolExtensionMethods { get; init; }

        /// <summary>SPI-only conformances harvested from <c>*.private.swiftinterface</c> —
        /// each entry is <c>"QualifiedType::ProtocolName"</c>. Populated when a
        /// <c>@_spi(...) extension Mod.Type : Proto1, Proto2</c> block is found and the
        /// matching public swiftinterface does not declare the same conformance. The
        /// <see cref="SwiftABIParser"/> filters these entries out of struct/class/enum
        /// conformance lists so the generated wrapper does not reference operators or
        /// protocol methods that are unreachable under a plain (non-@_spi) <c>import</c>.
        /// Empty when no private interface is available or when private/public agree.
        /// </summary>
        public required HashSet<string> SpiOnlyConformances { get; init; }

        /// <summary>Flat list of every direct member from every <c>extension X { ... }</c>
        /// block, module-context-free. Foreign-type-extension partitioning is deferred to
        /// <see cref="ResolveForeignExtensions"/> because <c>moduleTypeNames</c> is only
        /// available after the ABI parse. Same shape as
        /// <see cref="ProtocolExtensionMethods"/>'s value list, but keyed off
        /// <see cref="ExtensionMemberCandidate.ExtendedTypeName"/> instead of by
        /// protocol.</summary>
        public required List<ExtensionMemberCandidate> ExtensionMemberCandidates { get; init; }

        /// <summary>Public extension declarations the reader saw and did not take as
        /// <see cref="ExtensionMemberCandidates"/>, each with the reason. Order follows the file.</summary>
        public required List<DroppedExtensionCandidate> DroppedExtensionCandidates { get; init; }

        /// <summary>
        /// Best-effort lookup helper. Searches every position dictionary on this facts
        /// instance for <paramref name="key"/> and returns the first hit. Used by skip-
        /// emission sites that have a fact key but don't know which producer created it.
        /// Returns <c>null</c> when no position is recorded — that's the "best-effort"
        /// signal: facts derived from ABI JSON or synthesized decls have no source line.
        /// </summary>
        public SourcePosition? TryGetPosition(string key)
        {
            if (MainActorTypePositions.TryGetValue(key, out var p)) return p;
            if (AvailabilityAnnotationPositions.TryGetValue(key, out p)) return p;
            if (ConventionCProtocolPositions.TryGetValue(key, out p)) return p;
            return null;
        }

        /// <summary>
        /// The <see cref="DroppedExtensionCandidates"/> of extensions on another module's type, by the
        /// same rule <see cref="ResolveForeignExtensions"/> partitions candidates with.
        /// </summary>
        public IEnumerable<DroppedExtensionCandidate> ResolveForeignDroppedExtensionCandidates(
            string moduleName, ISet<string> moduleTypeNames, ISet<string>? ownObjCClassReceivers = null)
            => DroppedExtensionCandidates
                .Where(d => IsForeignExtensionTarget(d.ExtendedTypeName, moduleName, moduleTypeNames, ownObjCClassReceivers))
                .Select(d => QualifyOwnObjCClass(d.ExtendedTypeName, moduleName, ownObjCClassReceivers) is var receiver
                        && !string.Equals(receiver, d.ExtendedTypeName, StringComparison.Ordinal)
                    ? new DroppedExtensionCandidate
                    {
                        ExtendedTypeName = receiver,
                        Kind = d.Kind,
                        Name = d.Name,
                        PrintedName = d.PrintedName,
                        RawSignature = d.RawSignature,
                        IsStatic = d.IsStatic,
                        WhereClause = d.WhereClause,
                        Reason = d.Reason,
                    }
                    : d);

        /// <summary>
        /// An unqualified spelling of one of the module's own Objective-C classes, qualified by the
        /// module as the parser records the receiver; any other spelling unchanged.
        /// </summary>
        private static string QualifyOwnObjCClass(string extendedTypeName, string moduleName, ISet<string>? ownObjCClassReceivers)
            => extendedTypeName.IndexOf('.') < 0 && ownObjCClassReceivers?.Contains($"{moduleName}.{extendedTypeName}") == true
                ? $"{moduleName}.{extendedTypeName}"
                : extendedTypeName;

        /// <summary>
        /// The first-dot rule: a qualified target is foreign when its module is not
        /// <paramref name="moduleName"/>, an unqualified one when the module declares no type or
        /// protocol of that name; an extension of the module's own protocol is never foreign.
        /// The module's own Objective-C classes (<paramref name="ownObjCClassReceivers"/>, module-qualified)
        /// count as foreign however the target is spelled: the Swift half declares nothing to attach their
        /// extension members to, so the foreign-extension path is the one that binds them.
        /// </summary>
        private bool IsForeignExtensionTarget(
            string qualified, string moduleName, ISet<string> moduleTypeNames, ISet<string>? ownObjCClassReceivers)
        {
            var firstDotIdx = qualified.IndexOf('.');
            var typePath = firstDotIdx >= 0 ? qualified.Substring(firstDotIdx + 1) : qualified;
            if (ownObjCClassReceivers is { Count: > 0 } &&
                ownObjCClassReceivers.Contains(firstDotIdx >= 0 ? qualified : $"{moduleName}.{qualified}"))
                return true;

            // A target qualified by another module is foreign whatever this module names its own
            // declarations; an extension of this module's protocol is surfaced via
            // ProtocolExtensionMethods instead.
            if (firstDotIdx >= 0)
                return !string.Equals(qualified.Substring(0, firstDotIdx), moduleName, StringComparison.Ordinal);
            return !moduleTypeNames.Contains(typePath) && !ProtocolNames.Contains(typePath);
        }

        /// <summary>
        /// Partitions <see cref="ExtensionMemberCandidates"/> into a foreign-type-extension
        /// dictionary using the first-dot rule:
        /// <list type="bullet">
        /// <item>Qualified extension target (<c>Mod.X</c>) is foreign when the first segment
        /// is not <paramref name="moduleName"/>.</item>
        /// <item>Unqualified extension target (<c>X</c>) is foreign when neither
        /// <paramref name="moduleTypeNames"/> nor <see cref="ProtocolNames"/> contains it.</item>
        /// <item>Extensions of this module's protocols (an unqualified target, or one qualified by
        /// <paramref name="moduleName"/>, naming one of <see cref="ProtocolNames"/>) are excluded —
        /// they are surfaced via <see cref="ProtocolExtensionMethods"/>. Another module's type is
        /// foreign whatever this module names its protocols.</item>
        /// <item>The module's own Objective-C classes the Swift half extends
        /// (<paramref name="ownObjCClassReceivers"/>) are included however they are spelled; an
        /// unqualified spelling is keyed by its module-qualified name.</item>
        /// </list>
        /// Otherwise the result key is the verbatim <see cref="ExtensionMemberCandidate.ExtendedTypeName"/>;
        /// values are <see cref="ProtocolExtensionMethodDecl"/> instances with
        /// <c>ProtocolQualifiedName</c> set to the same key.
        /// </summary>
        public Dictionary<string, List<ProtocolExtensionMethodDecl>> ResolveForeignExtensions(
            string moduleName, ISet<string> moduleTypeNames, ISet<string>? ownObjCClassReceivers = null)
        {
            var result = new Dictionary<string, List<ProtocolExtensionMethodDecl>>();
            foreach (var candidate in ExtensionMemberCandidates)
            {
                if (!IsForeignExtensionTarget(candidate.ExtendedTypeName, moduleName, moduleTypeNames, ownObjCClassReceivers))
                    continue;
                var qualified = QualifyOwnObjCClass(candidate.ExtendedTypeName, moduleName, ownObjCClassReceivers);

                if (!result.TryGetValue(qualified, out var list))
                {
                    list = new List<ProtocolExtensionMethodDecl>();
                    result[qualified] = list;
                }
                list.Add(CandidateToDecl(candidate, qualified));
            }
            return result;
        }

        /// <summary>1:1 conversion from the candidate row to the decl shape downstream
        /// emitters expect. The only field that changes is the type-side key
        /// (<see cref="ExtensionMemberCandidate.ExtendedTypeName"/> →
        /// <see cref="ProtocolExtensionMethodDecl.ProtocolQualifiedName"/>).</summary>
        internal static ProtocolExtensionMethodDecl CandidateToDecl(
            ExtensionMemberCandidate candidate, string qualifiedName)
        {
            return new ProtocolExtensionMethodDecl
            {
                ProtocolQualifiedName = qualifiedName,
                MethodName = candidate.MethodName,
                RawSignature = candidate.RawSignature,
                PrintedName = candidate.PrintedName,
                ReturnsSelf = candidate.ReturnsSelf,
                IsMainActorIsolated = candidate.IsMainActorIsolated,
                IsStatic = candidate.IsStatic,
                IsProperty = candidate.IsProperty,
                HasSetter = candidate.HasSetter,
                IsDeprecated = candidate.IsDeprecated,
                IsMutating = candidate.IsMutating,
                WhereConstraints = new List<string>(candidate.WhereConstraints),
            };
        }

        /// <summary>
        /// These facts reduced to what a dependency read takes from its interface, every other fact
        /// empty: availability (the annotations and their source positions) and
        /// <see cref="OpenDeclarations"/>. The bound module refuses what the running OS lacks from the
        /// dependency's floors (a dependency enum's floored cases), and reads the dependency's classes
        /// and members open exactly where the dependency's own binding does, so a subclass's override
        /// of an inherited member agrees with the slot that binding projects. Every other dependency
        /// decision stays the one its ABI read makes.
        /// </summary>
        public SwiftInterfaceFacts ForDependencyRead()
        {
            var empty = Empty;
            return empty with
            {
                AvailabilityAnnotations = AvailabilityAnnotations,
                AvailabilityAnnotationPositions = AvailabilityAnnotationPositions,
                OpenDeclarations = OpenDeclarations,
            };
        }

        /// <summary>The "no swiftinterface" sentinel — every collection empty. Hand this to
        /// <see cref="SwiftABIParser"/> when no swiftinterface is available (dependency
        /// modules, test fixtures); behavior is identical to passing <c>null</c> for each
        /// individual map under the old API.
        /// <para/>
        /// Returns a fresh instance on every access. The fields are concrete mutable
        /// collections (matching producer return types and consumer signatures), so a shared
        /// singleton would let any caller's <c>.Add</c>/index-assign contaminate every other
        /// caller's "empty" baseline. A fresh instance per access keeps each empty fact bag
        /// isolated even if a downstream consumer mutates one of its collections.</summary>
        public static SwiftInterfaceFacts Empty => new()
        {
            InternalMemberKeys = new HashSet<string>(),
            PublicMemberNames = new HashSet<string>(),
            ParameterNames = new Dictionary<string, List<string>>(),
            TypedThrowsErrors = new Dictionary<string, string>(),
            ImplicitlyUnwrappedInitializers = new HashSet<string>(),
            OpenDeclarations = new HashSet<string>(),
            EnumCaseLabels = new Dictionary<string, List<string?>>(),
            EnumCaseRawValues = new Dictionary<string, string>(),
            PublicTypeNames = new HashSet<string>(),
            MainActorTypes = new HashSet<string>(),
            CustomActorTypes = new HashSet<string>(),
            CustomActorIsolatorMap = new Dictionary<string, string>(),
            ActorIsolatedMembers = new HashSet<string>(),
            MainActorIsolatedMembers = new HashSet<string>(),
            NonisolatedMembers = new HashSet<string>(),
            MarkerProtocolConformances = new Dictionary<string, List<string>>(),
            AvailabilityAnnotations = new Dictionary<string, List<AvailabilityAnnotation>>(),
            DefaultParameterValues = new Dictionary<string, List<string?>>(),
            AutoclosureParameters = new Dictionary<string, List<bool>>(),
            ConstLiteralParameters = new Dictionary<string, List<bool>>(),
            ClosureParameterAttributes = new Dictionary<string, List<List<string>>>(),
            ObjCRuntimeNames = new Dictionary<string, string>(),
            ClassInheritedTypes = new Dictionary<string, List<string>>(),
            ConformanceClauses = new Dictionary<string, List<ConformanceClause>>(),
            SubscriptLabels = new Dictionary<string, List<string>>(),
            VariadicMembers = new HashSet<string>(),
            AsyncAccessorMembers = new HashSet<string>(),
            ConventionCProtocols = new HashSet<string>(),
            HiddenRequirementProtocols = new Dictionary<string, HashSet<string>>(),
            MainActorTypePositions = new Dictionary<string, SourcePosition>(),
            AvailabilityAnnotationPositions = new Dictionary<string, SourcePosition>(),
            ConventionCProtocolPositions = new Dictionary<string, SourcePosition>(),
            ProtocolNames = new HashSet<string>(),
            ProtocolExtensionMethods = new Dictionary<string, List<ProtocolExtensionMethodDecl>>(),
            ExtensionMemberCandidates = new List<ExtensionMemberCandidate>(),
            DroppedExtensionCandidates = new List<DroppedExtensionCandidate>(),
            SpiOnlyConformances = new HashSet<string>(),
        };
    }

    /// <summary>
    /// One declaration of a type that names conformances, read from the swiftinterface: the
    /// inheritance-clause entries it names (dotted, as written) and the condition it attaches — an
    /// extension's generic arguments on the extended type and its <c>where</c> clause,
    /// whitespace-collapsed; empty for the type's own clause and for an unconstrained extension.
    /// </summary>
    public sealed record ConformanceClause(IReadOnlyList<string> InheritedTypes, string Condition)
    {
        /// <summary>Whether the declaration's conformances hold for every generic argument.</summary>
        public bool IsUnconditional => Condition.Length == 0;
    }
}
