// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace BindingsGeneration;

/// <summary>
/// The Swift-side facts one Swift-convention transition needs: what the callee is, how it takes
/// self, how it takes each parameter, what it returns and which effects it has. Facts are
/// semantic — they say what Swift declared, never where a value lands in a register. The physical
/// outcome (which loadable values Swift passes indirectly, which registers a lowered aggregate
/// occupies) is the planner's job, decided against swiftc's own lowering, so facts never encode a
/// size rule or a register.
/// <para>
/// Every field is filled from a typed source — the ABI JSON through the parser's model, a
/// type-metadata contract, a value-witness slot or a closure type — and never parsed back out of
/// rendered C#. Two facts records are equal when every fact is equal, so identical transitions
/// deduplicate by value.
/// </para>
/// </summary>
public sealed record SwiftCallFacts
{
    /// <summary>
    /// The facts schema version. Bump it on any change to the shape or meaning of a field, so a
    /// serialized record is never read under a different schema than the one that wrote it.
    /// </summary>
    public const int CurrentVersion = 4;

    /// <summary>The schema version this record was produced under.</summary>
    public int FactsVersion { get; init; } = CurrentVersion;

    /// <summary>What is called.</summary>
    public required SwiftCallTarget Target { get; init; }

    /// <summary>How the callee takes self.</summary>
    public required SwiftSelfFacts Self { get; init; }

    /// <summary>The formal parameters, in Swift order. Self, the error and an indirect result are not here.</summary>
    public required ImmutableArray<SwiftParameterFacts> Parameters { get; init; }

    /// <summary>The formal result.</summary>
    public required SwiftResultFacts Result { get; init; }

    /// <summary>Effects and features of the callee's function type.</summary>
    public required SwiftCallEffects Effects { get; init; }

    /// <summary>
    /// The generic signature in scope at the callee, the parent type's parameters included. Each
    /// parameter is passed as a metadata pointer and each conformance requirement as a witness
    /// table, after the formal parameters. Empty for a non-generic callee.
    /// </summary>
    public SwiftGenericSignatureFacts Generics { get; init; } = SwiftGenericSignatureFacts.Empty;

    /// <summary>
    /// The stable identity a ledger entry or a plan cites. A transition that calls a symbol is
    /// identified by that symbol; one that calls a function pointer by its pointer source.
    /// </summary>
    public string Id => Target.Symbol ?? Target.PointerSource ?? Target.Kind.ToString();

    /// <summary>
    /// Facts the source could not determine, each with its reason. Empty means complete. A
    /// non-empty list is never silently treated as complete: the planner refuses on it.
    /// </summary>
    public ImmutableArray<string> Unknowns { get; init; } = ImmutableArray<string>.Empty;

    /// <summary>True when every fact was determined.</summary>
    public bool IsComplete => Unknowns.IsDefaultOrEmpty;

    public bool Equals(SwiftCallFacts? other) =>
        other is not null
        && FactsVersion == other.FactsVersion
        && Target == other.Target
        && Self == other.Self
        && Result == other.Result
        && Effects == other.Effects
        && Generics == other.Generics
        && Parameters.AsSpan().SequenceEqual(other.Parameters.AsSpan())
        && Unknowns.AsSpan().SequenceEqual(other.Unknowns.AsSpan());

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(FactsVersion);
        hash.Add(Target);
        hash.Add(Self);
        hash.Add(Result);
        hash.Add(Effects);
        foreach (var parameter in Parameters)
            hash.Add(parameter);
        hash.Add(Generics);
        // A default list is an empty one, as IsComplete reads it.
        foreach (var unknown in Unknowns.IsDefault ? [] : Unknowns)
            hash.Add(unknown);
        return hash.ToHashCode();
    }
}

/// <summary>What kind of Swift entity a transition calls.</summary>
public enum SwiftCallTargetKind
{
    /// <summary>A module-level function.</summary>
    FreeFunction,

    /// <summary>A method of a type, instance or static, including an operator.</summary>
    Method,

    /// <summary>An initializer: the allocating entry (<c>fC</c>) or, for a class, the initializing one (<c>fc</c>).</summary>
    Initializer,

    /// <summary>A property or subscript accessor; <see cref="SwiftCallTarget.Accessor"/> says which.</summary>
    Accessor,

    /// <summary>A type-metadata accessor (<c>…Ma</c>).</summary>
    MetadataAccessor,

    /// <summary>A value-witness function called through a value-witness table slot.</summary>
    ValueWitness,

    /// <summary>A Swift closure invoked through its function pointer, with its context as self.</summary>
    ClosureInvocation,

    /// <summary>A Swift function the generator synthesized into the wrapper; its producer supplies the facts.</summary>
    SyntheticWrapper,
}

/// <summary>Which accessor of a property or subscript.</summary>
public enum SwiftAccessorKind
{
    None,
    Get,
    Set,

    /// <summary>The <c>modify</c> coroutine.</summary>
    Modify,

    /// <summary>The <c>read</c> coroutine.</summary>
    Read,
}

/// <summary>Which entry of the callee a symbol names.</summary>
public enum SwiftEntryKind
{
    /// <summary>The implementation itself, or the only entry there is.</summary>
    Implementation,

    /// <summary>The dispatch thunk (<c>…Tj</c>), which dispatches through the class vtable or the protocol witness table.</summary>
    DispatchThunk,

    /// <summary>A function pointer, not a symbol.</summary>
    FunctionPointer,
}

/// <summary>One platform's availability floor, as declared.</summary>
public sealed record SwiftAvailabilityFloor(string Platform, string Version);

/// <summary>The identity of the callee.</summary>
public sealed record SwiftCallTarget
{
    public required SwiftCallTargetKind Kind { get; init; }

    public SwiftAccessorKind Accessor { get; init; } = SwiftAccessorKind.None;

    public SwiftEntryKind Entry { get; init; } = SwiftEntryKind.Implementation;

    /// <summary>The mangled symbol called, or null for a function-pointer call.</summary>
    public string? Symbol { get; init; }

    /// <summary>
    /// For a function-pointer call, where the pointer comes from, as a stable name: a value-witness
    /// slot (<c>vwt.initializeWithCopy</c>) or a closure function (<c>closure</c>). Null for a symbol call.
    /// </summary>
    public string? PointerSource { get; init; }

    /// <summary>The Swift module that defines the callee, when it has one.</summary>
    public string? Module { get; init; }

    /// <summary>The module-qualified Swift name of the declaring type, or null for a free function or a pointer call.</summary>
    public string? DeclaringType { get; init; }

    /// <summary>The member's Swift name (a property's or subscript's name for an accessor).</summary>
    public string? MemberName { get; init; }

    /// <summary>
    /// Declared introduction floors, one per platform that declares one, sorted by platform. A
    /// runtime-support floor (one the generator derives) is not a declared floor and is not here.
    /// </summary>
    public ImmutableArray<SwiftAvailabilityFloor> Availability { get; init; } = ImmutableArray<SwiftAvailabilityFloor>.Empty;

    /// <summary>
    /// True when the member has a dispatch thunk of its own (<c>Symbol + Tj</c>): a Swift protocol
    /// requirement that owns its witness-table entry, or an overridable member of a non-final class.
    /// A requirement that restates one its protocol inherits owns no entry and has no thunk (see
    /// <see cref="InheritedDispatchThunk"/>); nor does an <c>@objc</c> protocol's, which is
    /// dispatched by message send.
    /// </summary>
    public bool HasDispatchThunk { get; init; }

    /// <summary>
    /// For a protocol requirement that restates one its protocol inherits (the ABI marks it
    /// <c>overriding</c>), the dispatch thunk of the requirement that owns the witness-table entry,
    /// found up the refinement chain: Swift emits no thunk for the restatement, and a caller reaches
    /// it through the owner's, lowered as the owner's facts say (the restatement may drop the owner's
    /// <c>throws</c>, or bind <c>Self</c> to a class, and lower otherwise). Null for any other member,
    /// and when the owner is not one requirement in hand (a refined protocol that is not declared to
    /// the generator, two inherited requirements the restatement overrides at once, or one of the
    /// same shape spelled with other types).
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? InheritedDispatchThunk { get; init; }

    /// <summary>
    /// For a <see cref="SwiftCallTargetKind.SyntheticWrapper"/>, the generator component that wrote the
    /// function into the wrapper and supplied these facts. Null for a declared callee.
    /// </summary>
    public SwiftWrapperSynthesizer? Synthesizer { get; init; }

    /// <summary>
    /// For a synthesized function, the declared symbol its body calls, when it forwards to exactly one.
    /// Provenance only: the synthesized function's own signature is what the facts describe.
    /// </summary>
    public string? Forwards { get; init; }

    /// <summary>
    /// Why a client of the defining module's public interface cannot name the callee: the member, or
    /// a type of its module it is declared in, is internal, <c>@usableFromInline internal</c>,
    /// unavailable or SPI. Null when a client can. Such a callee is reached by its symbol alone, so
    /// only evidence read from its definition, never a client's, can show how it is called.
    /// It says who can name the callee, not how it is called: it is not part of the target's identity
    /// (two producers that read the declaration through different interfaces never conflict over it),
    /// and it never changes a plan.
    /// </summary>
    public string? NotPublic { get; init; }

    public bool Equals(SwiftCallTarget? other) =>
        other is not null
        && Kind == other.Kind && Accessor == other.Accessor && Entry == other.Entry
        && Symbol == other.Symbol && PointerSource == other.PointerSource && Module == other.Module
        && DeclaringType == other.DeclaringType && MemberName == other.MemberName
        && HasDispatchThunk == other.HasDispatchThunk && InheritedDispatchThunk == other.InheritedDispatchThunk
        && Synthesizer == other.Synthesizer && Forwards == other.Forwards
        && Availability.AsSpan().SequenceEqual(other.Availability.AsSpan());

    public override int GetHashCode() =>
        HashCode.Combine(Kind, Accessor, Entry, Symbol, PointerSource, Module, DeclaringType, HashCode.Combine(MemberName, HasDispatchThunk, InheritedDispatchThunk, Synthesizer, Forwards));
}

/// <summary>
/// The generator components that synthesize a Swift function into the wrapper library and bind it
/// from C# with the Swift calling convention. Each one supplies the facts of what it writes, because
/// a synthesized function has no ABI JSON entry.
/// </summary>
public enum SwiftWrapperSynthesizer
{
    /// <summary>The async bridge (<c>…_async</c>): a synchronous entry that starts the task and reports through callbacks.</summary>
    AsyncBridge,

    /// <summary>The optional-pointer wrapper (<c>…_optbuf</c>): an optional existential or closure passed through a buffer.</summary>
    OptionalBuffer,

    /// <summary>The closure-parameter generic wrapper (<c>…_cdecl</c>): a generic member's closure arguments passed as a function and context pointer.</summary>
    ClosureParameterBridge,

    /// <summary>The generic closure bridge (<c>…_XC</c>, <c>…_XC_void</c>): a closure whose generic result travels through a buffer.</summary>
    GenericClosureBridge,

    /// <summary>The existential bypass (<c>SBSW_…</c>): a member whose existential parameters or result travel through caller buffers.</summary>
    ExistentialBypass,

    /// <summary>The foreign-type extension wrapper (<c>SBSW_…</c>): a module's extension member on another module's type.</summary>
    ForeignTypeExtension,

    /// <summary>The <c>ArraySlice</c> normalization wrapper: the member re-declared over <c>Array</c>.</summary>
    ArraySliceNormalization,

    /// <summary>The default-parameter overload (<c>DBW_…</c>): the member with trailing defaulted parameters trimmed.</summary>
    DefaultParameterOverload,

    /// <summary>The debug-parameter shim (<c>DBG_…</c>): the member with its <c>#file</c>/<c>#line</c>-style parameters left to their defaults.</summary>
    DebugParameterStrip,

    /// <summary>The marker-protocol overload (<c>…_MP_…</c>): the member re-declared over a concrete type in place of a marker-protocol existential.</summary>
    MarkerProtocolOverload,

    /// <summary>The method closure bridge on a generic parent (<c>SBSW_…</c>): an extension method taking the closure as a function and context pointer.</summary>
    MethodClosureBridge,

    /// <summary>The protocol-extension wrapper (<c>SBSW_…</c>): a protocol extension member called on an opened existential.</summary>
    ProtocolExtension,

    /// <summary>The Objective-C override property accessor (<c>SBSW_…</c>): an accessor of a Swift property overriding an Objective-C one.</summary>
    ObjCOverrideProperty,

    /// <summary>The opaque-return alias (<c>…_opaque</c>): the member re-declared to return its opaque result as an existential.</summary>
    OpaqueReturnAlias,
}

/// <summary>What the callee receives as self, semantically.</summary>
public enum SwiftCallSelfKind
{
    /// <summary>No self: a free function, a metadata accessor, a value witness.</summary>
    None,

    /// <summary>A class instance, an actor, or a class-bound generic self.</summary>
    Reference,

    /// <summary>A thick metatype: a class's static member or allocating initializer, a protocol extension's static member.</summary>
    ThickMetatype,

    /// <summary>A thin metatype: a struct's or enum's static member or initializer. It occupies no register.</summary>
    ThinMetatype,

    /// <summary>A value: an instance member of a struct or enum, or of a non-class-bound protocol extension.</summary>
    Value,

    /// <summary>A closure context, passed as self to the closure's function.</summary>
    ClosureContext,
}

/// <summary>How the callee treats a value or reference self.</summary>
public enum SwiftSelfMutation
{
    /// <summary>Self is not a value or reference (none, a metatype, a closure context).</summary>
    NotApplicable,

    /// <summary>The default: self is borrowed (guaranteed).</summary>
    Nonmutating,

    /// <summary><c>mutating</c>, a setter, or <c>modify</c>: self is inout.</summary>
    Mutating,

    /// <summary><c>consuming</c>: the callee takes ownership of self.</summary>
    Consuming,

    /// <summary><c>borrowing</c>: explicitly guaranteed.</summary>
    Borrowing,
}

/// <summary>Why the callee's self may be abstract.</summary>
public enum SwiftSelfAbstraction
{
    /// <summary>A concrete, non-generic declaring type.</summary>
    Concrete,

    /// <summary>A member of a generic type: it uses the unspecialized ABI.</summary>
    GenericParent,

    /// <summary>A protocol extension member: self is the generic <c>Self</c>.</summary>
    ProtocolExtension,

    /// <summary>A protocol requirement called through its dispatch thunk.</summary>
    ProtocolRequirement,
}

/// <summary>The callee's self.</summary>
public sealed record SwiftSelfFacts
{
    public static readonly SwiftSelfFacts None = new()
    {
        Kind = SwiftCallSelfKind.None,
        Mutation = SwiftSelfMutation.NotApplicable,
        Abstraction = SwiftSelfAbstraction.Concrete,
    };

    public required SwiftCallSelfKind Kind { get; init; }

    public required SwiftSelfMutation Mutation { get; init; }

    public required SwiftSelfAbstraction Abstraction { get; init; }

    /// <summary>The self type, or null when there is no self.</summary>
    public SwiftTypeFacts? Type { get; init; }
}

/// <summary>A formal parameter's ownership convention, as Swift declares it.</summary>
public enum SwiftParameterConvention
{
    /// <summary>Borrowed: the caller keeps ownership.</summary>
    Guaranteed,

    /// <summary>Consumed: the caller hands over a +1 value.</summary>
    Owned,

    /// <summary><c>inout</c>: the callee reads and writes the caller's storage.</summary>
    Inout,
}

/// <summary>Where a parameter's convention came from.</summary>
public enum SwiftConventionSource
{
    /// <summary>
    /// The declaration kind's default: owned for an initializer's or a setter's parameters (a
    /// subscript setter's indices included), guaranteed otherwise, and guaranteed for a
    /// non-escaping closure everywhere.
    /// </summary>
    Default,

    /// <summary>Spelled in the declaration: <c>inout</c>, <c>__owned</c>/<c>consuming</c>, <c>__shared</c>/<c>borrowing</c>.</summary>
    Explicit,
}

/// <summary>Whether a parameter is a closure, and whether it escapes.</summary>
public enum SwiftClosureKind
{
    NotClosure,
    Escaping,
    NonEscaping,
}

/// <summary>One formal parameter.</summary>
public sealed record SwiftParameterFacts
{
    /// <summary>Zero-based position among the formal parameters, in Swift order.</summary>
    public required int Index { get; init; }

    /// <summary>The argument label or internal name, for reading; never used to match.</summary>
    public string? Name { get; init; }

    public required SwiftTypeFacts Type { get; init; }

    public required SwiftParameterConvention Convention { get; init; }

    public required SwiftConventionSource ConventionSource { get; init; }

    public SwiftClosureKind Closure { get; init; } = SwiftClosureKind.NotClosure;

    public bool IsVariadic { get; init; }
}

/// <summary>The formal result.</summary>
public sealed record SwiftResultFacts
{
    public static readonly SwiftResultFacts Void = new() { Type = SwiftTypeFacts.Void };

    public required SwiftTypeFacts Type { get; init; }

    /// <summary>True for a void result.</summary>
    public bool IsVoid => Type.Category == SwiftTypeCategory.Void;

    /// <summary>A direct result is always returned owned (+1) to the caller.</summary>
    public SwiftParameterConvention Convention => SwiftParameterConvention.Owned;

    /// <summary>True for a failable initializer, whose result is <c>Optional&lt;Self&gt;</c>.</summary>
    public bool IsFailableInitializer { get; init; }
}

/// <summary>The broad kind of a Swift type, enough to tell a planner which classifier it needs.</summary>
public enum SwiftTypeCategory
{
    Void,
    Struct,
    Enum,
    Class,

    /// <summary>A protocol existential (<c>any P</c>, a protocol composition, <c>Any</c>, <c>AnyObject</c>).</summary>
    Existential,

    /// <summary>A generic parameter or a dependent member of one: always passed indirectly.</summary>
    GenericParameter,

    Tuple,
    Closure,
    Metatype,

    /// <summary>A named type the type database does not know. Recorded, never guessed.</summary>
    Unresolved,

    /// <summary>A raw machine word (a metadata request, a metadata or witness-table pointer, an enum tag).</summary>
    MachineWord,

    /// <summary>An opaque type (<c>some P</c>): one concrete type the callee chooses, known to the caller only through its metadata.</summary>
    Opaque,

    /// <summary>A <c>@convention(c)</c> function type: a bare C function pointer, one word with no context.</summary>
    CFunctionPointer,
}

/// <summary>How a Swift function value is represented, which decides how wide it is.</summary>
public enum SwiftFunctionRepresentation
{
    /// <summary>A Swift closure: a function pointer and a context, two words.</summary>
    Thick,

    /// <summary><c>@convention(block)</c>: one Objective-C block reference.</summary>
    Block,

    /// <summary><c>@convention(thin)</c>: one function pointer with no context.</summary>
    Thin,

    /// <summary><c>@convention(c)</c>: one C function pointer, called with the C convention.</summary>
    C,
}

/// <summary>A Swift type as the facts see it.</summary>
public sealed record SwiftTypeFacts
{
    public static readonly SwiftTypeFacts Void = new() { Spelling = "()", Category = SwiftTypeCategory.Void };

    /// <summary>The module-qualified Swift spelling, for reading and for matching facts to facts.</summary>
    public required string Spelling { get; init; }

    public required SwiftTypeCategory Category { get; init; }

    /// <summary>
    /// For a struct or enum, whether its layout is frozen (known to clients), when the source says.
    /// Null when the source does not say or the category has no layout of its own.
    /// </summary>
    public bool? IsFrozen { get; init; }

    /// <summary>
    /// For a class or existential, whether it is bound to classes (a single reference). For a
    /// generic parameter, true when its signature binds it to classes.
    /// </summary>
    public bool IsClassBound { get; init; }

    /// <summary>
    /// True when the type spells a class member's dynamic <c>Self</c>: the result <c>Self</c> or
    /// <c>Self?</c>, the only places Swift allows it. There <c>Self</c> is the type of the class
    /// instance, so it is one reference, though no generic signature names it. Only a result
    /// carries it; a bare <c>Self</c> is also <see cref="IsClassBound"/>.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool HasClassDynamicSelf { get; init; }

    /// <summary>
    /// The representation of every function type this type spells without a
    /// <c>@convention</c> attribute (a closure parameter, a closure in an <c>Optional</c>), when the
    /// source records it. Null when the type spells no such function type, or when the source does
    /// not say: the ABI descriptor prints a block, a thin function and a thick closure alike.
    /// </summary>
    public SwiftFunctionRepresentation? Representation { get; init; }

    /// <summary>
    /// The spellings of the Objective-C classes this type spells inside it (the payload of an
    /// <c>Optional</c>, a tuple element), each one object reference. The declaration's USR is
    /// what says a type is an Objective-C class, and the spelling does not carry it, so a lowering
    /// that reads the spelling back takes them from here. Default when it spells none.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public ImmutableArray<string> ObjCClasses { get; init; }

    public bool Equals(SwiftTypeFacts? other) =>
        other is not null
        && Spelling == other.Spelling
        && Category == other.Category
        && IsFrozen == other.IsFrozen
        && IsClassBound == other.IsClassBound
        && HasClassDynamicSelf == other.HasClassDynamicSelf
        && Representation == other.Representation
        && ObjCClasses.AsSpan().SequenceEqual(other.ObjCClasses.AsSpan());

    public override int GetHashCode() => HashCode.Combine(Spelling, Category, IsFrozen, IsClassBound, HasClassDynamicSelf, Representation);

    /// <summary>Creates a raw machine-word type.</summary>
    public static SwiftTypeFacts Word(string spelling) => new() { Spelling = spelling, Category = SwiftTypeCategory.MachineWord };
}

/// <summary>Effects and features of the callee's function type.</summary>
public sealed record SwiftCallEffects
{
    public static readonly SwiftCallEffects None = new();

    public bool Throws { get; init; }

    /// <summary>The thrown type of a typed <c>throws(E)</c>, or null for untyped throws or none.</summary>
    public string? TypedThrows { get; init; }

    public bool IsAsync { get; init; }

    /// <summary>A <c>read</c> or <c>modify</c> coroutine accessor.</summary>
    public bool IsCoroutine { get; init; }

    /// <summary>A parameter pack (<c>each T</c>) in the callee's generic signature.</summary>
    public bool HasParameterPacks { get; init; }
}

/// <summary>What a generic requirement asks of its subject.</summary>
public enum SwiftGenericRequirementKind
{
    /// <summary><c>T: P</c>. A witness table argument, unless <c>P</c> is an Objective-C protocol or a marker.</summary>
    Conformance,

    /// <summary><c>T == U</c>. No argument: it identifies two parameters.</summary>
    SameType,
}

/// <summary>One requirement of a generic signature.</summary>
/// <param name="Subject">The constrained type: a parameter, or a member path rooted at one (<c>τ_0_0.Element</c>).</param>
/// <param name="Target">The protocol, or the type the subject equals.</param>
public sealed record SwiftGenericRequirementFacts(string Subject, string Target, SwiftGenericRequirementKind Kind)
{
    /// <summary>
    /// What a conformance requirement's target is, which decides whether the callee takes a
    /// witness table for it and whether it binds the subject to classes. Unknown when the source
    /// does not say, and for a same-type requirement.
    /// </summary>
    public SwiftRequirementTargetKind TargetKind { get; init; }

    /// <summary>
    /// True when the requirement belongs to the signature of the type the member is declared in,
    /// not to the member (or an extension's <c>where</c> clause): a generic self's metadata carries it.
    /// </summary>
    public bool IsInherited { get; init; }

    /// <summary>True when the requirement adds a witness-table argument: a Swift protocol, class-bound or not.</summary>
    public bool PassesWitnessTable => Kind == SwiftGenericRequirementKind.Conformance
        && TargetKind is SwiftRequirementTargetKind.Protocol or SwiftRequirementTargetKind.ClassBoundProtocol;

    /// <summary>True when the requirement binds its subject to classes.</summary>
    public bool BindsToClasses => Kind == SwiftGenericRequirementKind.Conformance
        && TargetKind is SwiftRequirementTargetKind.ClassBoundProtocol or SwiftRequirementTargetKind.ObjCProtocol
            or SwiftRequirementTargetKind.AnyObject or SwiftRequirementTargetKind.Superclass;
}

/// <summary>What a conformance requirement's target is.</summary>
public enum SwiftRequirementTargetKind
{
    /// <summary>Not known, or not a conformance.</summary>
    Unknown,

    /// <summary>A Swift protocol not bound to classes: one witness table.</summary>
    Protocol,

    /// <summary>A Swift protocol bound to classes: one witness table, and the subject is a reference.</summary>
    ClassBoundProtocol,

    /// <summary>An <c>@objc</c> protocol: no witness table, and the subject is a reference.</summary>
    ObjCProtocol,

    /// <summary>A marker protocol (<c>Sendable</c>, <c>Copyable</c>, ...): nothing at run time.</summary>
    MarkerProtocol,

    /// <summary><c>AnyObject</c>: no witness table, and the subject is a reference.</summary>
    AnyObject,

    /// <summary>A superclass: no witness table, and the subject is a reference.</summary>
    Superclass,
}

/// <summary>The generic signature in scope at a callee.</summary>
public sealed record SwiftGenericSignatureFacts
{
    public static readonly SwiftGenericSignatureFacts Empty = new();

    /// <summary>The generic parameters in canonical (<c>τ_depth_index</c>) form, outermost first.</summary>
    public ImmutableArray<string> Parameters { get; init; } = ImmutableArray<string>.Empty;

    /// <summary>The requirements in declaration order.</summary>
    public ImmutableArray<SwiftGenericRequirementFacts> Requirements { get; init; } = ImmutableArray<SwiftGenericRequirementFacts>.Empty;

    /// <summary>
    /// The parameters the member declares itself, as opposed to those of the type it belongs to
    /// (which a generic self can carry in its metadata). Empty when the member declares none.
    /// </summary>
    public ImmutableArray<string> OwnParameters { get; init; } = ImmutableArray<string>.Empty;

    /// <summary>True when the signature has no parameters.</summary>
    public bool IsEmpty => Parameters.IsDefaultOrEmpty;

    /// <summary>
    /// Whether the generic parameter <paramref name="parameter"/> is bound to classes: true when a
    /// requirement on it says so, false when every requirement on it is known and none does, null
    /// when a requirement on it is not known or makes it equal to another type.
    /// </summary>
    public bool? IsClassBound(string parameter)
    {
        bool decided = true;
        foreach (var r in Requirements)
        {
            bool onParameter = string.Equals(r.Subject, parameter, StringComparison.Ordinal);
            if (r.Kind == SwiftGenericRequirementKind.SameType)
            {
                if (onParameter || string.Equals(r.Target, parameter, StringComparison.Ordinal))
                    decided = false;
                continue;
            }
            if (!onParameter)
                continue;
            if (r.BindsToClasses)
                return true;
            if (r.TargetKind == SwiftRequirementTargetKind.Unknown)
                decided = false;
        }
        return decided ? false : null;
    }

    public bool Equals(SwiftGenericSignatureFacts? other) =>
        other is not null
        && Parameters.AsSpan().SequenceEqual(other.Parameters.AsSpan())
        && Requirements.AsSpan().SequenceEqual(other.Requirements.AsSpan())
        && OwnParameters.AsSpan().SequenceEqual(other.OwnParameters.AsSpan());

    public override int GetHashCode() => HashCode.Combine(Parameters.Length, Requirements.Length);
}
