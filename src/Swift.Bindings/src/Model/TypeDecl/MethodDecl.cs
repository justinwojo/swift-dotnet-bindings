// Copyright (c) Microsoft Corporation.
// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

namespace BindingsGeneration
{
    /// <summary>
    /// Represents a method declaration.
    /// </summary>
    public sealed record MethodDecl : BaseDecl
    {
        /// <summary>
        /// The immutable parser ABI fact: the <c>@_silgen_name</c> / silgen mangled symbol for this
        /// declaration, as read from the ABI JSON. AF13 (Finding 13) made this <c>init</c>-only — it is
        /// never rewritten during emission. Emission-time symbol promotion (cdecl/thunk/wrapper
        /// re-targeting) lives on the emission-scoped <see cref="MethodEnvironment.EmissionSymbol"/>
        /// side table instead of mutating this in place. The <c>init</c> accessor still permits
        /// object-initializer and <c>with</c>-expression construction (e.g. synthesized overload decls).
        /// </summary>
        public required string MangledName { get; init; }

        /// <summary>
        /// Indicates if the method is a static method.
        /// </summary>
        public required MethodType MethodType { get; set; }

        /// <summary>
        /// Indicates if the method is a constructor.
        /// </summary>
        public required bool IsConstructor { get; set; }

        /// <summary>
        /// Indicates if the constructor is failable (init? or init!).
        /// When true, the initializer may return nil and should be emitted
        /// as a static factory method returning a nullable type.
        /// </summary>
        public bool IsFailable { get; set; } = false;

        /// <summary>
        /// For an initializer, how it initializes: designated or convenience (the ABI descriptor's
        /// <c>init_kind</c>). <see cref="SwiftInitializerKind.NotAnInitializer"/> on every other member.
        /// </summary>
        public SwiftInitializerKind InitializerKind { get; set; } = SwiftInitializerKind.NotAnInitializer;

        /// <summary>
        /// Whether the initializer is <c>required</c> (the ABI descriptor's <c>Required</c> attribute):
        /// every subclass must provide it.
        /// </summary>
        public bool IsRequiredInitializer { get; set; } = false;

        /// <summary>
        /// For an initializer, whether and how it can fail: <c>init?</c>, or <c>init!</c>, whose result
        /// Swift unwraps implicitly. The ABI descriptor prints both as an <c>Optional</c> result; only the
        /// interface tells them apart (<c>ImplicitlyUnwrappedInitializers</c>).
        /// <see cref="IsFailable"/> is true for both.
        /// </summary>
        public SwiftInitializerFailability InitializerFailability { get; set; } = SwiftInitializerFailability.NonFailable;

        /// <summary>
        /// Signature of the method.
        /// </summary>
        public required List<ArgumentDecl> CSSignature { get; set; }

        /// <summary>
        /// Indicates if method can throw an exception.
        /// </summary>
        public required bool Throws { get; set; }

        /// <summary>
        /// Indicates if the method is async.
        /// </summary>
        public required bool IsAsync { get; set; }

        /// <summary>
        /// Generic parameters of the method.
        /// </summary>
        public required List<GenericArgumentDecl> GenericParameters { get; set; }

        /// <summary>
        /// Indicates if the method is generic.
        /// </summary>
        public bool IsGeneric => GenericParameters.Count > 0;

        /// <summary>
        /// Finding 48: true when this method is a synthesized accessor — a getter/setter the
        /// parser produces for a stored property or subscript (and which the emitter renders as
        /// a <c>private</c> C# helper behind the public property/indexer). It is NOT an
        /// access-control level: Swift access control never reaches the generator (only public
        /// API is bound), so the field that once masqueraded as a <c>Visibility</c> enum only
        /// ever carried this one bit. Real method internal-ness is tracked separately by
        /// <c>BaseDecl.IsModuleInternal</c> (see parser-marshaler rule: use that, not a
        /// visibility enum, to avoid CS0737). Defaults to <c>false</c> (an ordinary method
        /// emits as <c>public</c>).
        /// </summary>
        public bool IsSynthesizedAccessor { get; set; } = false;

        /// <summary>
        /// Indicates if this method is a property accessor (getter or setter).
        /// When true, automatic type conversions should not be applied.
        /// </summary>
        public bool IsAccessor { get; set; } = false;

        /// <summary>
        /// For a property accessor whose property took a C# name its Swift name does not predict
        /// (<see cref="PropertyDecl.StaticRequirementDisambiguatedName"/>), the name input its private
        /// C# backing method is spelled from in place of <see cref="BaseDecl.Name"/> — e.g.
        /// <c>StaticMode_Get</c> for <c>mode_Get</c>. Null otherwise. C# only: the Swift wrapper still
        /// reads the property name back from <see cref="BaseDecl.Name"/>.
        /// </summary>
        public string? CSharpAccessorNameInput { get; private set; }

        /// <summary>Stamps <see cref="CSharpAccessorNameInput"/>; see there.</summary>
        public void MarkCSharpAccessorNameInput(string nameInput) => CSharpAccessorNameInput = nameInput;

        /// <summary>
        /// Indicates if this method is a subscript accessor (getter or setter).
        /// Used to exclude subscripts from decomposed Optional property patterns.
        /// </summary>
        public bool IsSubscriptAccessor { get; set; } = false;

        /// <summary>
        /// True for the getter or setter method the parser builds for a subscript, whatever name the
        /// emitter later gives it. Unlike <see cref="IsSubscriptAccessor"/>, which only the subscript
        /// wrapper paths set, it holds on every emission path.
        /// </summary>
        public bool BacksSubscript { get; init; } = false;

        /// <summary>
        /// True when the library ships this member, or the property or subscript this accessor
        /// belongs to, only in its simulator slice (<c>#if targetEnvironment(simulator)</c>). One
        /// managed assembly serves both slices and the device wrapper has no symbol for it, so the C#
        /// body refuses the call off the simulator with <see cref="System.PlatformNotSupportedException"/>
        /// rather than reach a missing entry point. Set by <see cref="SimulatorOnlyMembers"/>.
        /// </summary>
        public bool IsSimulatorOnly { get; set; } = false;

        /// <summary>
        /// For a property accessor, the reference ownership of the storage it reads or writes —
        /// the owning property's <c>weak</c>/<c>unowned</c> declaration, or
        /// <see cref="SwiftReferenceOwnership.Strong"/> for everything else.
        ///
        /// <para>Marshalling arms see the accessor's <see cref="MethodDecl"/>, never the property,
        /// so the fact has to travel with the accessor. It decides who roots an auto-wrapped
        /// existential carrier handed to a setter: non-retaining storage takes no reference on the
        /// conformer box, so the carrier has to follow the caller's own implementation object
        /// instead of Swift's liveness. The decision belongs to the SINK, not to the wire width,
        /// which is why every arm that wraps an implementation for a setter reads this one value
        /// rather than re-deriving it from the shape of the parameter.</para>
        /// </summary>
        public SwiftReferenceOwnership SinkReferenceOwnership { get; set; } = SwiftReferenceOwnership.Strong;

        /// <summary>
        /// Indicates if the method is mutating (modifies self on value types).
        /// Parsed from funcSelfKind in the ABI JSON.
        /// </summary>
        public bool IsMutating { get; set; } = false;

        /// <summary>
        /// Indicates if the method takes ownership of self (Swift's <c>consuming func</c>).
        /// Parsed from <c>funcSelfKind == "Consuming"</c> in the ABI JSON.
        /// On a <c>~Copyable</c> parent, self must be <c>move()</c>d out of the buffer rather than
        /// borrowed through <c>.pointee</c> (a borrow cannot be consumed), and the owning C# handle
        /// must be marked consumed so its value-witness Destroy does not run a second time.
        /// </summary>
        public bool IsConsuming { get; set; } = false;

        /// <summary>
        /// Indicates if the method borrows self read-only (Swift's <c>borrowing func</c>).
        /// Parsed from <c>funcSelfKind == "Borrowing"</c> in the ABI JSON.
        /// Borrowing self is reconstructed via a non-owning <c>.pointee</c> borrow through the pointer.
        /// </summary>
        public bool IsBorrowing { get; set; } = false;

        /// <summary>
        /// True for a setter declared <c>nonmutating set</c>: it takes a value self borrowed
        /// rather than inout. Parsed from the accessor's <c>NonMutating</c> declaration attribute.
        /// Only a setter carries it; every other value-type member already says how it takes self
        /// through <see cref="IsMutating"/>, <see cref="IsConsuming"/> and <see cref="IsBorrowing"/>.
        /// </summary>
        public bool IsNonmutating { get; set; } = false;

        /// <summary>
        /// True when the parser set <see cref="IsAsync"/> because the call crosses an isolation
        /// boundary (an actor-isolated instance method, an initializer of a custom-actor-isolated
        /// type), not because the declaration is <c>async</c>. The Swift symbol itself is then
        /// synchronous.
        /// </summary>
        public bool IsAsyncByIsolation { get; set; } = false;

        /// <summary>
        /// Whether this method or accessor is declared as 'final'.
        /// Final members use direct dispatch even inside non-final classes
        /// (bare symbols exported, no Tj dispatch thunk needed).
        /// Stored property accessors on let properties are implicitly final.
        /// </summary>
        public bool IsFinal { get; set; } = false;

        /// <summary>
        /// Whether this method overrides a superclass method.
        /// Parsed from the ABI JSON 'overriding' field or 'Override' in declAttributes.
        /// Used to emit 'override' keyword on C# methods.
        /// </summary>
        public bool IsOverride { get; set; } = false;

        /// <summary>
        /// Whether the declaration is <c>open</c> as Swift sees it: the ABI descriptor's
        /// <c>isOpen</c>, which the compiler sets only on a member that may be overridden outside its
        /// module. Read <see cref="IsSwiftOverridable"/>, which also folds in the containing class,
        /// <c>final</c> and extensions, rather than this alone.
        /// </summary>
        public bool IsOpen { get; set; } = false;

        /// <summary>
        /// Whether a subclass declared in this module overrides this method (set when the module's
        /// classes are linked, <see cref="SwiftOverridability.MarkSameModuleOverrides"/>). Swift lets a
        /// subclass in the defining module override a <c>public</c> member, so the C# projection of
        /// such a member keeps a virtual slot for the bound subclass's <c>override</c> even though
        /// nothing outside the module may override it.
        /// </summary>
        public bool IsOverriddenInModule { get; set; } = false;

        /// <summary>
        /// Whether code outside the defining module may override this member in Swift
        /// (<see cref="SwiftOverridability.IsSwiftOverridable(MethodDecl)"/>).
        /// </summary>
        public bool IsSwiftOverridable => SwiftOverridability.IsSwiftOverridable(this);

        /// <summary>
        /// Emission result for a class instance method: whether its C# declaration carries an
        /// overridable slot (<c>virtual</c>, or an <c>override</c> that is not sealed). Null when
        /// it was not emitted as a class instance method. Persisted on
        /// <see cref="EmittedClassMethod.HasVirtualSlot"/> so a binding of a subclass in another
        /// generation pass knows whether a C# <c>override</c> of it compiles.
        /// </summary>
        public bool? EmittedWithVirtualSlot { get; set; }

        /// <summary>
        /// Emission result for a class method: a key for the C# parameter list its declaration was
        /// written with, equal for two declarations exactly when C# overload identity reads their
        /// parameter lists as one (built by the wrapper emitter's <c>BuildEmittedCSharpSignature</c>).
        /// Together with <see cref="EmittedCSharpName"/> it tells a subclass's member whether it hides
        /// this one in C#. Null when it was not emitted as a class method.
        /// </summary>
        public string? EmittedCSharpSignature { get; set; }

        /// <summary>
        /// Whether the declaration carries <c>@_disfavoredOverload</c> (the ABI JSON's
        /// <c>DisfavoredOverload</c> decl attribute). Swift's overload resolution ranks a disfavored
        /// declaration below every other viable candidate, so a generated wrapper that calls this
        /// declaration by name with some defaulted arguments omitted can silently reach a favored
        /// same-named sibling instead. <see cref="SwiftOverloadCallPinning"/> reads it.
        /// </summary>
        public bool IsDisfavoredOverload { get; set; } = false;

        /// <summary>
        /// Whether the declaration is <c>rethrows</c> (the ABI JSON's <c>Rethrows</c> decl attribute;
        /// <see cref="Throws"/> is then also true). A protocol requirement declared <c>rethrows</c>
        /// is witnessed only by a <c>rethrows</c> or non-throwing function, never by a <c>throws</c>
        /// one, so a generated witness renders the effect it reads here.
        /// </summary>
        public bool IsRethrows { get; set; } = false;

        /// <summary>
        /// For a decl synthesized from a real declaration under a different symbol (a per-conformer
        /// concrete specialization of a generic method), the declaration it was synthesized from.
        /// The synthesized decl calls that declaration by name, so overload analysis has to treat it,
        /// not the synthesized copy, as the call's target; otherwise the original would look like a
        /// competing same-named sibling. Null for a decl parsed from the module.
        /// </summary>
        public MethodDecl? SpecializedFrom { get; init; }

        /// <summary>
        /// The parameter list as Swift declares it, once emission has removed the debug parameters
        /// (<c>#file</c>, <c>#line</c>, ...) from <see cref="CSSignature"/> because a shim now
        /// supplies them; null while nothing has been removed. Swift still sees, and resolves calls
        /// against, the full list.
        /// </summary>
        public List<ArgumentDecl>? SignatureBeforeDebugStrip { get; set; }

        /// <summary>
        /// For a protocol requirement inherited from a protocol of an SDK module the run never loads,
        /// added to the refining protocol by <see cref="UnboundParentRequirements"/>, the qualified name
        /// of the protocol that declares it; null for a declaration the module itself declares. Such a
        /// requirement has no symbol here: its <see cref="MangledName"/> is synthetic.
        /// </summary>
        public string? InheritedFromUnboundProtocol { get; init; }

        /// <summary>
        /// Raw genericSig string from ABI JSON (e.g., "&lt;τ_0_0 where τ_0_0 == Foundation.Data?&gt;").
        /// Used to detect constructors with same-type constraints on parent generic params,
        /// which prevent the protocol factory pattern from working.
        /// </summary>
        public string? RawGenericSig { get; set; }

        /// <summary>
        /// The structured form of <see cref="RawGenericSig"/> (Finding 19): the single grammar that
        /// every method-signature predicate queries instead of hand-scanning the raw string. Computed
        /// on access (not cached in a backing field, which would perturb record equality); the parse
        /// is cheap and these signatures are short.
        /// </summary>
        public GenericSignatureModel ParsedGenericSignature =>
            GenericSignatureParser.ParseSignature(RawGenericSig);

        /// <summary>
        /// Set to true during emission when this method passes all validation gates and is
        /// actually written to the C# output. Used by override resolution to verify that a
        /// base class method exists in the emitted C# hierarchy (not just the parsed model).
        /// </summary>
        public bool WasEmitted { get; set; } = false;

        /// <summary>
        /// Marks this method as emitted. The single mutation entry point for <see cref="WasEmitted"/>
        /// — every emitter that successfully writes a method stamps it through here rather than
        /// assigning the flag inline, so "an emitter that produced a member stamps it" lives in one
        /// place (pinned by <c>WasEmittedAssignmentCountTests</c>).
        /// </summary>
        public void MarkEmitted() => WasEmitted = true;

        /// <summary>
        /// The actual emitted public C# method name as it appears in the generated source —
        /// post-NameProvider renames (property/nested-type collisions, "Get" prefix, "Async"
        /// suffix, builder rules) AND post-collision-disambiguation (when two Swift overloads
        /// project to the same C# signature, the overload-name resolver hands the losers a
        /// label- or type-derived base name via <c>MethodEnvironment.DisambiguatedNameInput</c>,
        /// so <c>configure(zebra:)</c> emits as <c>ConfigureZebra</c>). Stamped by the conductor
        /// right after <c>handler.Emit</c> returns, when <see cref="WasEmitted"/> is true. Null
        /// until emission. Cross-module override verification reads this directly so the
        /// downstream module's verifier sees the truth, not a recomputation that lacks the
        /// emission-time disambiguation.
        /// </summary>
        public string? EmittedCSharpName { get; set; }

        /// <summary>
        /// The static factory name a failable initializer emitted under (<c>TryCreate</c>, or the
        /// label-disambiguated <c>TryCreateWith…</c> a colliding sibling recovered as), or null until it
        /// emits. Stamped alongside <see cref="EmittedCSharpName"/>, which for an initializer holds the
        /// constructor name and so cannot say which factory it became. The default-argument trims of a
        /// later initializer read it to tell a same-named factory, which they may duplicate, from a
        /// differently named one, which they cannot.
        /// </summary>
        public string? EmittedFailableFactoryName { get; set; }

        /// <summary>
        /// The disambiguated Swift-level base name the overload resolver assigned this method at
        /// emission time, or null when it emitted under its natural name. Stamped alongside
        /// <see cref="EmittedCSharpName"/>.
        ///
        /// Exists so a derived class can tell WHY an ancestor slot carries the C# name it does. An
        /// override must adopt the ancestor's emitted name when that name came from overload
        /// disambiguation (the override's own body has only one member, so recomputing gives the bare
        /// name and the vtable slot is missed), but must NOT adopt when the ancestor was merely renamed
        /// for a property collision the derived class does not have. The old scheme could read that
        /// distinction off the name itself — a trailing digit meant disambiguation — which stops working
        /// once disambiguated names are ordinary words; this flag carries the fact explicitly instead of
        /// re-deriving it from the spelling. An override that adopted such a name carries the
        /// ancestor's input, so the fact survives any number of further overrides.
        /// </summary>
        public string? EmittedOverloadNameInput { get; set; }

        /// <summary>
        /// Indicates the method is @usableFromInline internal — visible in the ABI but not
        /// callable from external modules. Used by ArraySlice normalization to skip generating
        /// wrapper extensions for inaccessible methods.
        /// </summary>
        public bool IsModuleInternal { get; set; } = false;

        /// <summary>
        /// Whether this method is marked @_spi (System Programming Interface).
        /// @_spi members on public types are only visible to SPI consumers (e.g., other modules
        /// in the same package) and should not appear in generated bindings.
        /// </summary>
        public bool IsSpiProtected { get; set; } = false;

        /// <summary>
        /// Whether this is an @objc optional protocol method.
        /// ObjC protocols can declare optional methods that conforming types may omit.
        /// When called on a protocol existential, optional methods return Optional results
        /// and require ?. chaining. Witness dispatch and EveryProtocol conformance should
        /// skip these methods.
        /// </summary>
        public bool IsObjCOptional { get; set; } = false;

        /// <summary>
        /// Whether this method is compiler-synthesized (implicit inherited constructor).
        /// Parsed from the ABI JSON 'implicit' field. Used to filter out inherited
        /// constructors that appear in the ABI but are not callable from external code.
        /// </summary>
        public bool IsImplicit { get; set; } = false;

        /// <summary>
        /// Whether this method is actor-isolated via a per-member annotation (e.g., @MainActor or @ProcessingActor).
        /// Does NOT include isolation inherited from the parent type — that uses TypeDecl.IsMainActorIsolated
        /// or ClassDecl.IsActor. Both @MainActor and custom global actors set this flag.
        /// </summary>
        public bool IsActorIsolated { get; set; } = false;

        /// <summary>
        /// Whether this method is specifically @MainActor-isolated (per-member annotation).
        /// A subset of IsActorIsolated — true only for @MainActor, false for custom actors like @ProcessingActor.
        /// Used to decide whether a @_cdecl wrapper needs @MainActor annotation (vs. blocking entirely).
        /// </summary>
        public bool IsMainActorIsolated { get; set; } = false;

        /// <summary>
        /// Whether this method is declared nonisolated (opts out of containing type's isolation).
        /// </summary>
        public bool IsNonisolated { get; set; } = false;

        /// <summary>
        /// When true, PInvokeEmitter uses the wrapper library (AsyncLibraryName) instead of the module library.
        /// Set by normalization emitters that generate Swift wrapper functions.
        /// </summary>
        public bool UsesWrapperLibrary { get; set; } = false;

        /// <summary>
        /// When true, escaping closure parameters are adapted via a Cdecl Swift wrapper.
        /// The P/Invoke signature uses separate (funcPtr, context) IntPtr pairs instead of
        /// SwiftClosureData, and callbacks use CallConvCdecl instead of CallConvSwift.
        /// Set by MethodHandler (and wrapper generators) before SignatureHandler builds P/Invoke signature.
        /// Does NOT imply explicit IntPtr self — see <see cref="UsesFreeFunctionWrapper"/>.
        /// </summary>
        public bool HasClosureCdeclWrapper { get; set; } = false;

        /// <summary>
        /// When true, the Swift wrapper is a free function (not extension method), so self
        /// is passed as explicit IntPtr parameter instead of SwiftSelf register.
        /// Only set for standalone closure wrappers where closures are the sole wrapping reason.
        /// NOT set for wrapper generator paths (ArraySlice, DefaultParam, Existential) which
        /// use extension methods with implicit self.
        /// </summary>
        public bool UsesFreeFunctionWrapper { get; set; } = false;

        /// <summary>
        /// When true, large Optional parameters (e.g., Optional&lt;String&gt;) are passed via
        /// UnsafeRawPointer in a generated Swift wrapper, avoiding IntPtr truncation.
        /// The C# side passes a pointer to the full Optional buffer instead of reading
        /// only 8 bytes through PayloadBuffer&lt;IntPtr&gt;.
        /// </summary>
        public bool HasOptionalPointerWrapper { get; set; } = false;

        /// <summary>
        /// When true, the P/Invoke entry point for this method is not exported by the library's TBD.
        /// Calling this method at runtime will throw <see cref="System.EntryPointNotFoundException"/>.
        /// Set by <see cref="MethodHandler"/> during symbol cross-referencing.
        /// </summary>
        public bool IsMissingExportedSymbol { get; set; } = false;

        /// <summary>
        /// The typed error type for methods declared with Swift's typed throws syntax
        /// (e.g., <c>throws(ParseError)</c>). Parsed from the .swiftinterface file.
        /// When non-null, the generated code throws <c>SwiftException&lt;TError&gt;</c>
        /// instead of <c>SwiftRuntimeException</c> (sync) or <c>SwiftException</c> (async).
        /// </summary>
        public TypeSpec? ThrownErrorType { get; set; }

        /// <summary>
        /// Whether this method uses Swift's typed throws syntax.
        /// </summary>
        public bool HasTypedThrows => ThrownErrorType != null;

        /// <summary>
        /// When true, this method has a generic closure parameter that is handled via
        /// the monomorphized Swift wrapper bridge (Pattern A: sync, method-generic, noescape,
        /// identity-forwarding return). The Swift wrapper specializes T=UnsafeMutableRawPointer
        /// and passes a pre-allocated result buffer. The C# side uses a GCHandle-based callback
        /// with aligned buffer allocation and VWT lifecycle management.
        /// Set by MethodHandler when IsMethodGenericClosureEligible returns true.
        /// </summary>
        public bool HasGenericClosureBridge { get; set; } = false;

        /// <summary>
        /// When true, this method has throwing closure parameters that will produce
        /// simplified Action/Func overloads via <see cref="ThrowingClosureSimplificationEmitter"/>.
        /// Set during pre-scan in MethodHandler before WrapperEmitter so the original method
        /// gets [EditorBrowsable(Never)] in the standard attribute pipeline.
        /// </summary>
        public bool HasThrowingClosureSimplification { get; set; } = false;

        /// <summary>
        /// When true, this is the raw <c>makeAsyncIterator()</c> factory of an
        /// AsyncSequence-conforming type whose <c>IAsyncEnumerable&lt;T&gt;</c> bridge
        /// was emitted, so consumers have the idiomatic <c>await foreach</c> path.
        /// The method stays public and callable for advanced use, but gets
        /// <c>[EditorBrowsable(Never)]</c> so it no longer clutters IntelliSense.
        /// Set by the host handler (via <see cref="AsyncSequenceEmitter.TryHideRawIteratorSurface"/>)
        /// ONLY when the Element gate succeeds — a sequence whose Element is
        /// unprojectable emits no bridge, so its raw factory stays visible as the
        /// sole consumption path.
        /// </summary>
        public bool HideRawAsyncIteratorSurface { get; set; } = false;

        /// <summary>
        /// When true, one or more parameters of this method are Swift variadic parameters
        /// (e.g., String..., Disposable...). The ABI JSON represents these as Array&lt;T&gt;,
        /// but the actual Swift API expects T... — passing [T] where T... is expected causes
        /// a compilation error. Detected from the demangler's IsVariadic flag on the inner
        /// element type of the Array parameter.
        /// @_cdecl wrappers cannot call variadic methods correctly, so this blocks wrapper emission.
        /// </summary>
        public bool HasVariadicParameter { get; set; } = false;

        /// <summary>
        /// When true, this method was synthesized from a protocol extension method
        /// parsed from a .swiftinterface file. Protocol extension methods use static
        /// dispatch and are called via generated @_silgen_name Swift wrappers.
        /// </summary>
        public bool IsProtocolExtensionMethod { get; set; } = false;

        /// <summary>
        /// For a method synthesized from a protocol extension member (<see cref="IsProtocolExtensionMethod"/>),
        /// the module-qualified name of the protocol whose extension declares it. The member is emitted on
        /// the conformer, but the Swift declaration it calls is the protocol extension's, which a member the
        /// conformer declares itself under the same name would shadow.
        /// </summary>
        public string? ExtendedProtocolName { get; set; }

        /// <summary>
        /// When true, this synthetic method actually wraps a read-only protocol-extension
        /// PROPERTY default surfaced as a zero-parameter getter method (see
        /// <c>ProtocolExtensionEmitter</c>). The Swift member is read as a property
        /// (<c>instance.name</c>), NOT invoked (<c>instance.name()</c>): any wrapper body
        /// that renders the call — the free-function path or the concrete-specialization
        /// (CSM) path for generic parents — MUST omit the call parens for these, or swiftc
        /// rejects the wrapper with "cannot call value of non-function type". The
        /// <c>IsProperty</c> signal is otherwise lost once the property is lowered into a
        /// <see cref="MethodDecl"/>, so this flag carries it forward.
        /// </summary>
        public bool IsExtensionPropertyGetter { get; set; } = false;

        /// <summary>
        /// For a synthetic method that wraps the SETTER of a settable protocol-extension property
        /// (see <c>ProtocolExtensionEmitter</c>), the property's Swift name. The method is named
        /// <c>setX</c> so it projects as <c>SetX(value)</c> beside the getter's <c>GetX()</c>; the Swift
        /// declaration it stands for is the property, which this names. Null for every other method.
        /// </summary>
        public string? ExtensionPropertySetterOf { get; set; }

        /// <summary>
        /// Stable cross-emitter identity for the underlying Swift method that this
        /// wrapper claims. Used by
        /// <see cref="ModuleEmissionContext.TryClaimWrapperSymbol"/> so two emitters
        /// reaching the same Swift method through different naming schemes
        /// (<c>MethodWrapperEmitter</c>'s hash-based <c>SBW_&lt;Module&gt;_&lt;Type&gt;_&lt;method&gt;_&lt;hash8&gt;</c>
        /// vs. <c>ProtocolExtensionEmitter</c>'s label-based
        /// <c>SBW_&lt;FlatType&gt;_&lt;method&gt;_&lt;labels&gt;</c>) collapse to a single
        /// structural identity rather than competing for two distinct symbol-string
        /// registrations. Synthetic protocol-extension methods carry a key built
        /// from <c>ProtocolQualifiedName::PrintedName::RawSignature</c> so genuine
        /// Swift overloads that share external labels but differ on parameter type
        /// stay distinct. <c>null</c> on ordinary methods, where the rendered
        /// <c>SBW_</c> symbol string is used as the structural identity directly.
        /// </summary>
        public string? StructuralIdentityKey { get; set; }

        /// <summary>
        /// Whether this method is defined in a Swift extension (isFromExtension in ABI JSON).
        /// Extension methods use static dispatch — they have no vtable entry and no Tj
        /// dispatch thunk symbol. ComputeEntryPoint must NOT append "Tj" for these methods.
        /// This is critical for cross-module extensions (one module extending a class defined
        /// in another module) where Tj thunks don't exist in any binary.
        /// </summary>
        public bool IsExtensionMethod { get; set; } = false;

        /// <summary>
        /// Whether this method is a protocol requirement (protocolReq=true in ABI JSON).
        /// Protocol requirements must be implemented by conforming types. Extension default
        /// methods (protocolReq=false) provide default implementations and don't need stubs
        /// in EveryProtocol conformances. Used by MissingRequirements detection to avoid
        /// false positives when only extension defaults fail ABI parsing.
        /// </summary>
        public bool IsProtocolRequirement { get; set; } = false;

        /// <summary>
        /// The wrapper strategy for this method's P/Invoke routing.
        /// Enforces mutual exclusivity of CdeclConstructor/CdeclProperty/CdeclMethod
        /// by the type system instead of guard ordering.
        /// </summary>
        public WrapperStrategy WrapperStrategy { get; set; } = WrapperStrategy.None;

        /// <summary>
        /// When true, this constructor uses a @_cdecl Swift wrapper with C calling convention.
        /// Routes constructor P/Invokes through CallingConvention.Cdecl.
        /// Set by ConstructorWrapperEmitter before SignatureHandler construction.
        /// </summary>
        public bool UsesCdeclConstructorWrapper
        {
            get => WrapperStrategy == WrapperStrategy.CdeclConstructor;
            set { if (value) WrapperStrategy = WrapperStrategy.CdeclConstructor;
                  else if (WrapperStrategy == WrapperStrategy.CdeclConstructor) WrapperStrategy = WrapperStrategy.None; }
        }

        /// <summary>
        /// When true, this property accessor uses a @_cdecl Swift wrapper with C calling convention.
        /// Routes property getter/setter P/Invokes through CallingConvention.Cdecl.
        /// Set by PropertyWrapperEmitter before SignatureHandler construction.
        /// </summary>
        public bool UsesCdeclPropertyWrapper
        {
            get => WrapperStrategy == WrapperStrategy.CdeclProperty;
            set { if (value) WrapperStrategy = WrapperStrategy.CdeclProperty;
                  else if (WrapperStrategy == WrapperStrategy.CdeclProperty) WrapperStrategy = WrapperStrategy.None; }
        }

        /// <summary>
        /// When true, this method uses a @_cdecl Swift wrapper with C calling convention.
        /// Routes method P/Invokes through CallingConvention.Cdecl.
        /// Set by MethodWrapperEmitter before SignatureHandler construction.
        /// </summary>
        public bool UsesCdeclMethodWrapper
        {
            get => WrapperStrategy == WrapperStrategy.CdeclMethod;
            set { if (value) WrapperStrategy = WrapperStrategy.CdeclMethod;
                  else if (WrapperStrategy == WrapperStrategy.CdeclMethod) WrapperStrategy = WrapperStrategy.None; }
        }

        /// <summary>
        /// Computed property: true if any @_cdecl wrapper is active (constructor, property, or method).
        /// Used in PInvokeEmitter and MethodMarshalPlanBuilder to route through Cdecl calling convention.
        /// </summary>
        public bool UsesCdeclWrapper => WrapperStrategy is WrapperStrategy.CdeclConstructor
            or WrapperStrategy.CdeclProperty
            or WrapperStrategy.CdeclMethod;

        /// <summary>
        /// Computed property: true if this method is routed through a native ARM64 assembly thunk.
        /// Thunks bridge cdecl → swiftcc at the native level, eliminating the need for @_cdecl
        /// Swift wrappers or CallConvSwift runtime support.
        /// </summary>
        public bool UsesNativeThunk => WrapperStrategy == WrapperStrategy.NativeThunk;

        /// <summary>
        /// Whether the native ARM64 thunk assembly has already been emitted for this method.
        /// Set by PropertyHandler and SubscriptHandler when they emit thunks directly,
        /// to prevent MethodHandler from emitting a duplicate thunk.
        /// </summary>
        public bool ThunkAssemblyEmitted { get; set; } = false;

        /// <summary>
        /// When set, this method was originally an async property getter routed through
        /// method emission. Contains the original Swift property name for the async wrapper
        /// call expression (e.g., "image" → "await instance.image" instead of "instance.getImage()").
        /// </summary>
        public string? AsyncPropertyName { get; set; }

        /// <summary>
        /// Whether this method has closure parameters handled by the @_cdecl wrapper.
        /// Set by MethodHandler when UsesCdeclMethodWrapper/UsesCdeclConstructorWrapper is set
        /// on a method with closures.
        /// </summary>
        public bool HasClosureParams { get; set; } = false;

        /// <summary>
        /// Whether this accessor installs a closure into Swift property storage. Stored property
        /// closures escape by construction even when the ABI parser does not stamp the synthetic
        /// setter parameter with <c>@escaping</c>. Managed handle declaration, callback recovery,
        /// transfer and cleanup all consult this flag through
        /// <see cref="WrapperValidation.IsEffectivelyEscaping(ClosureTypeSpec, TypeSpec, ClosureHandler, MethodDecl)"/>.
        /// </summary>
        public bool IsStoredClosurePropertySetter { get; set; } = false;

        /// <summary>
        /// Whether this method's @_cdecl wrapper opens the method's OWN generic parameters from
        /// type-argument metadata instead of carrying generic context it cannot express.
        /// Set by MethodHandler alongside <see cref="UsesCdeclMethodWrapper"/>; read by the
        /// signature contract, the P/Invoke emitter and the marshal plan so both sides of the
        /// seam agree on the parameter list. Explicit rather than re-derived at each site so a
        /// synthesized decl can never be routed here by a predicate that happens to match.
        /// </summary>
        public bool UsesMethodLevelGenericOpening { get; set; } = false;

        /// <summary>
        /// True when closure params should use Cdecl marshalling (IntPtr funcPtr + IntPtr context).
        /// Covers standalone closure wrappers (HasClosureCdeclWrapper) and @_cdecl wrappers
        /// (method or constructor) that handle closure params inline.
        /// </summary>
        public bool HasCdeclClosureMarshalling => HasClosureCdeclWrapper || (UsesCdeclWrapper && HasClosureParams);

        /// <summary>
        /// When true, this constructor had unsupported optional closure params that were
        /// stripped from CSSignature. The @_cdecl wrapper passes nil for them.
        /// Set by MethodHandler when forcing a wrapper for constructors with collection params
        /// whose only blocking factor is unsupported optional closures.
        /// </summary>
        public bool HasNilOptionalClosures { get; set; } = false;

        /// <summary>
        /// The original argument list (excluding return) before optional closures were stripped,
        /// with each entry marked as kept or nil. Used by ConstructorWrapperEmitter to emit
        /// nil args at the correct positions in the forwarding call.
        /// Each entry is (arg, isNilClosure, argLabel) where isNilClosure=true means this
        /// was a stripped optional closure that should be passed as nil.
        /// </summary>
        public List<(ArgumentDecl Arg, bool IsNilClosure, string ArgLabel)>? OriginalArgsWithNilClosures { get; set; }

        /// <summary>
        /// When true, this member's signature contains an unsupported closure parameter that
        /// the generator cannot bridge today. Instead of skipping the member entirely (which
        /// hides the API from consumers), the emitter writes a tombstoned-but-reachable
        /// declaration: the unsupported closure parameter projects to <c>object?</c>, the
        /// member carries <c>[Obsolete(... DiagnosticId = "SB0005")]</c> plus
        /// <c>[UnsupportedSwiftType("Unsupported closure fallback", ...)]</c>, and the body
        /// throws <see cref="System.NotSupportedException"/>. Set in HandleBaseDecl /
        /// ModuleHandler when ValidateMethodEmission returns UnsupportedClosure and the
        /// member is tombstone-eligible (see ClosureParamTombstoneEmitter.IsEligible).
        /// </summary>
        public bool IsClosureParamTombstone { get; set; } = false;

        /// <summary>
        /// When true, this decl is a reduced overload synthesized by the pre-gate
        /// trailing-default rescue: a clone of a member that the gate dropped solely because a
        /// trailing default-valued parameter had an unbindable type, with those trailing
        /// parameters removed. The clone KEEPS the original full-ABI <c>MangledName</c> but emits
        /// FEWER arguments, so it is correct ONLY when realized by a @_cdecl wrapper whose Swift
        /// body calls the declaration by name with the kept arguments and lets Swift supply the
        /// dropped trailing defaults. A native ARM64 thunk cannot do this — it emits
        /// <c>bl &lt;swift_symbol&gt;</c> straight to the full-ABI symbol and has no way to fill a
        /// Swift default, so it would call that symbol with the dropped parameter's register left
        /// uninitialized (garbage → runtime fault). The handler prefers a thunk over a @_cdecl
        /// wrapper whenever one is eligible, so this flag forces the @_cdecl path:
        /// <see cref="NativeThunkEmitter.ShouldEmitThunk"/> returns false for any decl carrying it.
        /// </summary>
        public bool IsGateReducedOverload { get; set; } = false;

        /// <summary>
        /// For a gate-reduced overload (<see cref="IsGateReducedOverload"/>), the declaration it was
        /// reduced from and where each parameter it kept sits in that declaration's list. Its wrapper
        /// calls that declaration by name, so overload analysis replays the call against the full
        /// list, the dropped parameters included. Null for every other decl.
        /// </summary>
        internal GateReductionOrigin? GateReducedFrom { get; init; }

        /// <summary>
        /// For a reduced-arity overload that leaves trailing defaulted parameters to Swift, the
        /// declaration whose defaults it omits. Null for every other decl.
        /// </summary>
        internal MethodDecl? DefaultArgumentsOmittedFrom { get; init; }

        /// <summary>
        /// For a reduced-arity overload that leaves defaulted parameters to Swift
        /// (<see cref="DefaultArgumentsOmittedFrom"/>), the indices of the parameters it leaves out,
        /// in that declaration's list with the return excluded. A wrapper that calls the declaration
        /// itself rather than through the shim replays the shim's call from these. Null for every
        /// other decl.
        /// </summary>
        internal IReadOnlySet<int>? OmittedArgumentIndices { get; init; }

        /// <summary>
        /// The Swift declaration this decl's C# name is shaped from: the full declaration for a
        /// reduced-arity overload (default-argument or gate-reduced), this decl otherwise. A name
        /// decision that reads the parameter list (the noun-getter <c>Get</c> prefix) reads it here,
        /// so every C# form of one Swift declaration takes the same base name.
        /// </summary>
        internal MethodDecl NamingDeclaration =>
            (DefaultArgumentsOmittedFrom ?? GateReducedFrom?.Original) is { } source && !ReferenceEquals(source, this)
                ? source.NamingDeclaration
                : this;

        /// <summary>
        /// True for a reduced-arity (default-argument) overload whose Swift side is a
        /// <c>@_silgen_name</c> shim that fills the dropped defaults. The shim takes every
        /// parameter <c>OptionalPointerWrapperEmitter.ShouldWidenParam</c> widens as an address,
        /// so a @_cdecl wrapper in front of it forwards that address instead of rebuilding the
        /// value itself.
        /// </summary>
        public bool CallsDefaultArgumentShim { get; init; } = false;

        /// <summary>
        /// True when the native function this decl's P/Invoke reaches is a top-level Swift function,
        /// although the decl still models a member of its parent type — a bypass wrapper that rebuilds
        /// the member call from Swift source and takes every input as an ordinary argument. A
        /// top-level function has no self register, so
        /// <see cref="MarshallingHelpers.RequiresClassMetatypeSelf"/> must not supply the parent's
        /// metatype there. Unlike <see cref="UsesFreeFunctionWrapper"/> it changes nothing else about
        /// how the signature is lowered.
        /// </summary>
        public bool TargetsTopLevelFunction { get; init; } = false;
    }

    /// <summary>
    /// Represents a method type.
    /// </summary>
    public enum MethodType
    {
        /// <summary>
        /// Indicates that the method is an instance method.
        /// </summary>
        Instance,

        /// <summary>
        /// Indicates that the method is a static method.
        /// </summary>
        Static
    }

    /// <summary>
    /// Describes how a method's P/Invoke is routed to the Swift library.
    /// Replaces the previous mutually-exclusive boolean flags on MethodDecl.
    /// </summary>
    public enum WrapperStrategy
    {
        /// <summary>Default: no wrapper or thunk. Uses CallConvSwift for direct Swift symbol P/Invoke.</summary>
        None,

        /// <summary>Constructor routed through a @_cdecl Swift wrapper.</summary>
        CdeclConstructor,

        /// <summary>Property accessor routed through a @_cdecl Swift wrapper.</summary>
        CdeclProperty,

        /// <summary>Method routed through a @_cdecl Swift wrapper.</summary>
        CdeclMethod,

        /// <summary>Method routed through a native ARM64 assembly thunk (cdecl → swiftcc bridge).</summary>
        NativeThunk,
    }

    /// <summary>
    /// The declaration a gate-reduced overload was reduced from, and for each parameter the overload
    /// kept (in order, the result excluded) its index in <paramref name="Original"/>'s parameter list.
    /// </summary>
    internal sealed record GateReductionOrigin(MethodDecl Original, IReadOnlyList<int> KeptIndices);
}
