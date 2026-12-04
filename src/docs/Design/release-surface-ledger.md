# Release surface ledger

This ledger accounts for the public surface of the release candidate against the last shipped
release (SDK `sdk-v0.20.2`, Apple supplement `apple-v26.2.9`). It covers four surfaces: the
BindingTests corpus, `SwiftBindings.Runtime`, `SwiftBindings.Apple`, and the Apple framework
bindings regenerated with both generators: RealityFoundation, RealityKit, MusicKit and AppIntents
first, then, in the release checkpoint at the end of this file, every shipped Apple framework
package and the downstream third-party bindings.

Every member that was public in the previous release and is now removed, skipped or guarded has a
row with its reason, the engines it affects and one disposition:

| Disposition | Meaning |
|---|---|
| unsafe-before | The member was public but called Swift incorrectly; the fix that withdrew it is cited. Recovery is post-release. |
| refused-pre-native | The member is still public and guarded: it throws `SwiftTransitionUnsupportedException` before native work on the named engines and runs elsewhere. The recovering route is named. |
| withdrawn | Removed by a bridge withdrawal, a pinned-extension rule or the verify-recover loop. |
| intended | A deliberate surface change (rename, reshaped API) with a replacement. |
| regression | An unintended loss. Fixed in this release, or listed as a release blocker. |
| behaviour change | The member keeps its signature but behaves differently at run time; the change and how to get the old behaviour are stated. |
| additive-with-obsolete | Renamed, with the old spelling kept as an `[Obsolete]`, `[EditorBrowsable(Never)]` forwarder to the new name: code compiled against the old name still builds, with a warning. |

Engines are named as in `SwiftTransitionGuard`: NativeAOT, CoreCLR with JIT, Mono (JIT and full
AOT), CoreCLR interpreter arm64, CoreCLR interpreter x64. The previous release supported .NET 10
only, so the .NET 11 CoreCLR interpreter rows describe engines that release never ran on.

## BindingTests corpus

Compared: the API-manifest baseline at `sdk-v0.20.2` with the branch's, the skip-surface markers in
the generated C# at both points, and a metadata listing of every public and protected member of
`CompileCheck.dll` built from each generator (21825 rows at `sdk-v0.20.2`, 24622 on the branch
before the fixture added below).

| Measure | sdk-v0.20.2 | Branch (first measurement) | Candidate (`4600d8f2`) | Candidate (`5ab97b23`) | Change against sdk-v0.20.2 |
|---|---|---|---|---|---|
| API-manifest members | 6146 | 6983 | 7160 | 7262 | 1116 added, 0 removed: every (module, signature) entry of `sdk-v0.20.2` is in the candidate's baseline |
| Members whose entry point moved (same C# signature) | | 43 | 43 | 43 | 15 direct Swift call → `@_cdecl` wrapper, 27 `@_cdecl` wrapper → native thunk, 1 wrapper → wrapper |
| Skip-surface markers | 348 | 348 | 372 | 372 | `SB0001` 23 → 10, `Unsupported` 284 → 305, `UnsupportedSwiftType` 41 → 57 |
| Members carrying a transition guard | none (no guard existed) | 3 | not re-measured | not re-measured | see below |

The candidate columns read the committed API-manifest and skip-surface baselines; the moved entry
points are the API manifest's own entry-point column, unchanged since the first measurement. The
24 markers gained since the first measurement all come from fixtures added after it and are listed
under "Candidate changes since the first measurement" below. Between `4600d8f2` and `5ab97b23` the
manifest gains 102 entries and loses or moves none (baseline `git_sha` `11a9e29c`), and the
skip-surface baseline is unchanged.

### Members public in sdk-v0.20.2 that are now removed, reshaped, skipped or guarded

| Member | Change | Engines affected | Disposition |
|---|---|---|---|
| `SetterOnlyCallbackHolder.OnConfigChanged` | `{set}` became `{get set}`: the binding now reads the stored callback back. | none | intended (a getter was added; every existing use compiles) |
| `PinnedQuery<T>.Make(int)`, `PinnedQuery<T>.Make(nint)` | At `sdk-v0.20.2` both were `[Obsolete]` tombstones that threw `NotSupportedException` on every engine: the result is a non-frozen generic struct returned indirectly and no wrapper could call it. Now both make a guarded direct Swift-convention call (one shared import, shape `LoweredSignature`); the bridge plan is refused because the lowering predictor does not model a same-type requirement between generic parameters. | Refused before native work on the CoreCLR interpreter x64 (.NET 11 Debug under Rosetta) only. They now run on NativeAOT, CoreCLR with JIT, Mono and the arm64 interpreter, where they used to throw. | refused-pre-native; recovers through a bridge once the predictor models same-type requirements |
| `IRowAdapter`, `SimpleRowAdapter` | `RowAdapter`'s requirement `layoutedAdapter(from: some RowLayout)` used to fail ingestion (an opaque parameter adds a generic parameter the sugared signature does not name), which dropped the requirement silently and left `IRowAdapter` empty. It now parses like the equivalent generic requirement: `IRowAdapter` declares `LayoutedAdapter(AnyType)` behind an `SB0010` marker, and `SimpleRowAdapter`, whose witness cannot take that projection, no longer declares `: IRowAdapter` (reported as `ConformanceNotFullyImplementable`). Code that used a `SimpleRowAdapter` as an `IRowAdapter` stops compiling; that conformance had no requirement it could call. | none | intended (an interface that hid a requirement now declares it) |
| `DependencyLoader.LoadDependencyAsync(int, IDependencyProtocol, CancellationToken)` | Removed; the callback form `LoadDependency(int, IDependencyProtocol, Action<IDependencyProtocol>)` is unchanged. The overload completed its `Task` with the protocol proxy its completion handler was handed, but Swift lends that value for the call only: the proxy does not own it, so once the handler returned the `Task`'s result could point at a released value. A completion handler that the closure bridge does not carry and whose value the callback hands over as a wrapper of Swift's own container (an `any Error`, or a proxy of a Swift protocol) no longer gets a `Task` overload; a handler that reads the value inside the callback keeps working. Existential values the callback copies into a value of its own (an `Any` unboxed to a plain value, a protocol with no proxy read into an owning box) keep theirs. | all | unsafe-before (a value used after Swift released it) |
| A method whose `@escaping` closure takes `any Error` or `(any Error)?` and whose callback takes the direct Swift-convention lane (the `@_cdecl` closure adapter and the closure bridges do not carry it), for example fixture `CompletionOrdinaryShapes.Report(int?, Action<AnyError>)` | Skipped and reported (`UnsupportedClosure`: the closure parameter passes the error by value in registers, a lowering the direct callback does not model). The callback declared the boxed error as a five-word existential container, which it receives as the address of a copy, and read `(any Error)?` as the address of the value, so it compiled and wrapped the box's own header words: reading the error crashed. No BindingTests member other than the two fixture controls reaches this lane. | all | unsafe-before (a crash when Swift calls the closure with an error) |
| `GlobalActorIsolatedClass.Count`, `.Label`; `GlobalActorIsolatedDefaultArgClass.Depth`, `.Label`; `GlobalActorIsolatedThrowingClass.Value`; `GlobalActorStorageBoundary.StableTag`, `.StableDepth`, `.MutableCount`, `.DoubledCount`, `.PrivatelySet` | Each was a synchronous C# property that called Swift's own accessor directly, bypassing the class's global actor, so a read raced the actor's own writes (Swift requires an `await` for these reads from any other module, a stored `let` included). The getters are now `Get{Name}Async`, which read on the actor's executor, as an actor's isolated properties and the classes' isolated methods already did. Only isolated code can write `MutableCount`, so its setter has no binding and is reported as `ActorIsolatedSetter`; the class's isolated methods are the way to change its state. A class on a global actor that satisfies a same-module protocol's property requirement with such a property no longer lists that protocol's `I{Protocol}` interface (it has no synchronous property to implement it with; the drop is reported as `ConformanceNotFullyImplementable`), and an isolated `description` no longer backs a `ToString()` override. Conformances to protocols nested in a type are now checked like those to top-level protocols. | all | unsafe-before (fixed by lifting actor-isolated property getters to async in the parser) |
| Static properties and static methods isolated to a global actor other than the main actor (the type's isolation or the member's own attribute). No member public at `sdk-v0.20.2` has this shape, so the row counts in no total; the fixtures `GlobalActorStaticRegistry`, `GlobalActorStaticNamespace` and `GlobalActorAttributedStatics` cover it. | Such a static bound as a synchronous C# member that called Swift's own accessor or method directly, on the caller's thread, so it ran off the actor and raced the actor's own writes (Swift requires an `await` for these from any other module). Each now binds as its isolated instance counterpart does: a static property as `Get{Name}Async`, a static method as an async method, both of which run on the actor's executor. Only isolated code can write an isolated static `var`, so its setter has no binding and is reported as `ActorIsolatedSetter`. A `nonisolated` static, an `actor`'s own static (an actor isolates its instances, not its type) and a `@MainActor` static stay synchronous. An `actor`'s own static now calls a `@_cdecl` wrapper or native thunk rather than Swift's symbol directly, with its C# signature unchanged: `BindingsTestGlobalActor.Shared`, public at `sdk-v0.20.2`, moved its entry point from Swift's getter to a thunk. A consumer that regenerates a binding with such statics must move to the async members. Two parents have no async bridge for these statics, so there they are reported skips instead of racing bindings: an enum with cases (projected as a C# enum) and a generic class. | all | unsafe-before (fixed by lifting isolated static getters and static methods to async in the parser) |
| The isolation of each member now reaches that member alone. No member public at `sdk-v0.20.2` has a shape this changes, so the row counts in no total; the fixtures `GlobalActorStaticNamesakes`, `GlobalActorOverloadIsolation`, `GlobalActorInstanceOverloads`, `GlobalActorGenericBox<Value>`, `GenericAsyncStatics<Element>`, `GlobalActorCasedEnum`, `MainActorUnsafeCounter`, `GlobalActorUnsafeCounter`, `UnsafeTallyActor` and the module-level `globalActorFreeRunsOnExecutor()` and `globalActorFreeProbe(_:)` cover it. | The parser recorded a member's isolation under its type and name alone, so it reached every member sharing that name: an isolated instance `var` made its plain static namesake async, and one isolated overload made a plain overload of the same name async (or, under a `nonisolated` sibling, kept the isolated one synchronous, racing the actor). Each fact now names the member's staticness and, where overloads differ, its parameter types; a member the parser cannot place keeps the safe reading (an actor's member stays async). A static on an enum with cases now binds on its `{Enum}Extensions` class as `Get{Name}Async` or an async method, and a static of a generic class binds as an async method of the class, each running on the actor's executor (the previous row reported both as skips); a declared-`async` static of a generic class binds the same way. A plain static property beside an instance namesake whose getter is async now binds as a property, since only same-shaped namesakes collide in C#. A `nonisolated(unsafe)` stored variable of an isolated type is now taken as nonisolated, as Swift takes it: it binds as a synchronous property rather than an async getter, and carries no main-thread guard on a `@MainActor` type. An `async` instance member of an enum with cases had no bridge here and stayed a reported skip; the next row binds it. | all | unsafe-before (fixed by keying isolation facts by staticness and signature; schema 20) |
| Isolation on the member shapes the rows above left out: subscripts, module-level variables, top-level `nonisolated` free functions, statics of generic structs, `async` instance members of an enum with cases, and overloads told apart only by `inout` or by a type's qualification. No member public at `sdk-v0.20.2` has a shape this changes, so the row counts in no total; the fixtures `GlobalActorSubscriptBox`, `MainActorSubscriptBox`, `GlobalActorInoutOverloads`, `GlobalActorQualifiedOverloads`, `GlobalActorGenericValue<Value>`, `GenericAsyncValueStatics<Element>`, `AsyncCasedTier`, `AsyncKeywordMembers`, `AsyncGetterNameCollision`, `GlobalActorCollidingCasedEnum` and the module-level `globalActorFreeScale(_:)` overloads cover it. | A subscript isolated to a global actor bound as a synchronous indexer that ran off the actor; reading it takes an `await`, which a C# indexer cannot express, so it is now withheld and reported (`UnsupportedSignature`), while a `nonisolated` subscript stays an indexer and a `@MainActor` one stays an indexer with the Debug main-thread guard. A module-level variable is still not bound, but is now reported as a skipped member naming its isolation instead of being absent from the report. A top-level `nonisolated` free function beside an isolated namesake now stays synchronous. An isolated or declared-`async` static of a generic struct binds as an async static of the struct (it was a reported skip). An `async` instance method, isolated instance method or async getter of an enum with cases binds on `{Enum}Extensions` as a Task-returning extension member taking the enum value (`{Name}Async`, `Get{Name}Async`); the value crosses as the enum's raw scalar, as it does for the synchronous extension members, and a `mutating` one is refused with a report row, since the change it makes could not reach the caller's copy. An async member named by a C# keyword (`checked`) is now called by its Swift name in the wrapper; its C# name keeps the keyword policy's `_checkedAsync`. An async getter whose `Get{Name}Async` name a sibling property already spells (`count` beside `getCountAsync`), on a class or on `{Enum}Extensions`, now yields as a method does (`GetCountMethodAsync`) instead of both being withdrawn for CS0102. Overloads whose parameter types differ only by `inout` or by a type's enclosing type now keep their own isolation and OS floor (the interface facts gain a qualified-signature key; schema 22), where they used to fall back to the family's safe reading; the wrapper no longer pins an `inout` overload with a cast that drops its `inout`. A subscript whose ABI name drops its argument label reads its isolation under the label the interface gives it. | all | unsafe-before (isolated subscripts) and fixed (the other shapes); schema 22 |
| A synchronous member isolated to an actor (method, static, initializer or free function, on an actor, a global-actor type, a generic type or an enum with cases) beside a same-named declared-`async` overload that accepts the same call. No member public at `sdk-v0.20.2` has this shape, so the row counts in no total; the fixtures in `Async/IsolatedOverloadPinning.swift` (`IsolatedPinActor`, `IsolatedPinGlobalActorBox`, `IsolatedPinGenericValue<Element>`, `IsolatedPinGenericBox<Element>`, `IsolatedPinTier`, `IsolatedPinCreated`, `IsolatedPinTwinActor`, `isolatedPinFreeBump(_:)`) cover it. | The binding awaits such a member, and from that async body Swift prefers an `async` declaration over a synchronous one, so a sibling like `bump(_:extra: = 100) async` took the call meant for `bump(_:)`: the C# member silently ran the other Swift function. The wrapper now calls the member by its full name (`bump(_:)(value)`), which only declarations with exactly its labels share. Where it cannot (no parameters, a trimmed default, a variadic) and a declared-`async` sibling takes the call, or where an `async` twin has the same full name, the member is withheld and reported as `AmbiguousSwiftOverloadCall`; the twin binds as the C# member. | all | unsafe-before (fixed by calling lifted members by their full name) |
| The shapes of an awaited isolated member the row above left out: an isolated extension member this module adds to another module's type, an isolated protocol requirement's witness on a conforming class and the forwarding type a protocol with extension defaults gets, a generic isolated member bound through its concrete specializations, and a member reached through a trimmed default-parameter overload. No member public at `sdk-v0.20.2` has these shapes, so the row counts in no total; the fixtures `DependencyPinTarget` (extended in `CrossModule/IsolatedCrossModulePinning.swift`, declared in the dependency), `IsolatedPinCounter`/`IsolatedPinCounterImpl` and `IsolatedPinMeasurer` (`Async/IsolatedRequirementPinning.swift`) cover them. | Each awaited its member by base name, where Swift prefers a same-named `async` declaration that accepts the call: one the extension declares, one the dependency declares on the type, or one a protocol extension adds. The pinning check now also sees the siblings the type's declaring module, any other dependency extending it, a dependency superclass or a conformed protocol's extension declare, and where such a declaration was not parsed (a dependency read only from its database, a conformed protocol of a module the generation did not parse, or a same-named member a parsed module adds in an extension of another module's protocol, which the parser keeps without a signature), a call by base name is withheld, and a call by full name too when that member has the same full name; the wrapper calls the member by its full name or withholds it as `AmbiguousSwiftOverloadCall`. A class whose requirement witness is withheld this way no longer declares the protocol's interface unless a default interface member covers the requirement (`IsolatedPinCounterImpl` no longer lists `IIsolatedPinCounter`), since it could not implement it. The forwarding type witnesses a requirement isolated to the protocol's actor synchronously, as the protocol declares it, instead of as an `async` member a sibling's name could shadow. A generic isolated member is asked about each specialization once its types are concrete, so a declared-`async` sibling taking a type no conformer is no longer withholds every specialization (`IsolatedPinMeasurer.MeasureAsync(IsolatedPinSquare)` and `(IsolatedPinLine)` now bind), and a specialization a sibling does take is withheld with a row naming its conformer. The async wrapper of a trimmed default-parameter overload now passes the defaults the shorter call would otherwise leave Swift to choose a sibling by, as the synchronous trim's shim already did; this also changes the call of a declared-`async` trim with such a sibling. | all | unsafe-before (fixed by widening the sibling lookup and pinning each await site) |
| A `mutating` synchronous member of an enum with cases (projected as a C# enum). Never public before: each was withdrawn by wrapper verification (the wrapper bound the case with `let`), so the members are additions; `Enums/MutatingCasedEnums.swift` covers them. | The member binds on `{Enum}Extensions` as an extension taking its receiver by reference (`this ref {Enum} self`): after the call the variable holds the case the Swift member left in `self`, as a Swift variable does after `value.toggle()`, including when the member throws after mutating. Calling one on a value that is not a variable does not compile, as in Swift. An `async` mutating member stays refused. | none | intended (additions) |
| A member isolated to an actor, or declared `async`, that takes an `inout` parameter. Never public before: each was withdrawn by ABI validation (`SWIFTBIND145`) and reported as an emitter fault. | Now refused before emission as `UnsupportedSignature`, with a report row naming the parameter: the binding awaits the member from a task that outlives the call, so the parameter's write-back has no caller storage to land in. | none | intended (an honest report row replaces an emitter-fault withdrawal) |

No other member present at `sdk-v0.20.2` is removed, reshaped, skipped or guarded: no member gained
a skip marker or an `[Obsolete]` marker, and 18 lost one. `NestedProtoOuter.Notify` has since lost its `SB0008` marker as
well: a protocol nested in a type (`NestedProtoOuter.Listener`) now gets a reverse-dispatch proxy,
so a C# implementation passed to it is called. A nested protocol whose simple name another protocol
of the module shares still gets no proxy and is reported (`EveryProtocolConformanceSkipped`): proxies
are named, and their suppression recorded, by simple name, so its proxy would take the other
protocol's name (and, as before this change, its suppression also drops the other protocol's wrap
fallback; the BindingTests corpus has no such pair). The other skip-surface changes are:

- Skipped at both points, now with a marker in the generated C#: `SearchableTypeRegistry.allTypes()`
  (an existential-metatype array; `sdk-v0.20.2` listed it only in `binding-report.json`).
- Fixtures added since `sdk-v0.20.2`, never public before: `GridLayoutRegistry.create/register`,
  `MacAuthenticator.tag`, `TaggedKeyDeriver.deriveKey` (associated-type constraints),
  `ParentContextChoice.Seeded` (generic-enum payload case), `ReturnedClosureVendor.makeApplier`,
  `makeAsyncCounter`, `makeCFunctionApplier` and `storedPairMaker` (closure contracts),
  `WitnessPayload.encode/init` (synthesized `Codable`), and two `Unsupported closure fallback`
  markers.
- Reason text only, skipped at both points: `ZeroWitnessClosureHost.makeAnyDescriber`,
  `makeAnyProducer`, `makePointAnyDescriber`, `makeSendableProducer`, `makeStringProducer` and
  `makeTagAnyDescriber`, and `SearchableTypeRegistry.types`.
- Now bound: `ConventionCDebugParamLoader`, `ConventionCMultiClosureLoader` and
  `ConventionCValidatedLoader` initializers, and 12 members that lost their `SB0001` marker because
  they now reach Swift through a wrapper, thunk or bridge.

### Guarded members that were not public before

| Member | Shapes | Why it has no bridge |
|---|---|---|
| `FoundationRawValueBox<TElement, TFailure>.Flipped(bool)` | `SelfRegister`, `LoweredSignature` | The result `ObjCBool` is declared in another module and is not in the carrier table. This fixture is the exposure report's named positive control: the exposure gate fails unless the final artifact attributes exactly one direct row to it. |

The residual-guard check finds four hazardous imports in `CompileCheck.dll`: `Flipped`, the one
import both `Make` overloads share, and two `StaffRoster.firstEntry` imports that no public member
reaches (the public `FirstEntry` overloads call through other routes). Three guard calls protect
the three public members. `Swift.Runtime.dll` and `SwiftBindings.Apple.dll` have none.

### Fixture added for the regressions fixed below

`Generics/PinnedOverloadScopes.swift` reproduces the two overload-pinning regressions the Apple
framework comparison found: a subclass repeating its superclass's `required init`
(`PinnedInitDerived(value:)`) and an initializer in a constrained extension
(`extension PinnedTransition where Value == PinnedEndpointA`) beside a specialization for another
type. Its members are additions; `PinnedOverloadScopesTests` checks that each default-omitting
member runs the declaration it names, with the default Swift supplies. The
`PinnedEndpointA` specialization meets both initializers, so its short factories stay declined
(listed under `suppressedAmbiguousOverloads` in `binding-emission-report.json`). The constrained
initializer has no open-generic form, so it adds one `Unsupported` skip marker to the corpus.

`PinnedUrlOrSequenceSession` reproduces the third: a `URL` initializer beside a generic one whose
input must be a `Sequence` of samples. `PinnedUrlOrSequenceSession(NSUrl)` and the full form are
additions, and `PinnedOverloadScopesTests` checks that both run the `URL` initializer. C# has no
generic constructors, so the generic initializer adds one `Unsupported` skip marker.

### Overload sets whose optional tails overlapped

Two same-named members whose C# optional tails cover the same leading parameters tie a call that
stops inside both tails (CS0121), and an async member's trailing `CancellationToken` is such a
tail. Swift resolves the same call to the declaration needing fewer defaults, so the generator now
makes the longer member's overlapping defaults required in C# (`OverloadDefaultFloor`); equal-arity
members, which Swift also rejects, both require the diverging argument. Only the C# `= value` is
dropped: the metadata signature is unchanged (binary compatible) and Swift still applies its
default. Positional calls that stop inside the overlap were ambiguous before and now bind the
shorter member. A call that reached the longer member by naming a later argument and skipping an
overlapping one (`picker.Pick(1, offset: 4)`) compiled before and now has to pass the skipped
argument too; that is the source change accepted here.

| Member | Change | Engines affected | Disposition |
|---|---|---|---|
| `OverlapPicker.Pick(int, int, int)` | `scale` is required; `offset = 5` stays | none | intended (source change, accepted for this release) |
| `OverlapPicker.ReadAsync(int, int, CancellationToken)` | `retries` is required | none | intended |
| `OverlapPicker.ObserveAsync(int, Action<int>?, CancellationToken)` | `onEvent` is required | none | intended |
| `OverlapPicker.Blend(int, int)`, `OverlapPicker.Blend(int, string)` | the second parameter is required in both | none | intended |
| `OverlapCounter(int, int, int)` | `step` is required; `limit = 10` stays | none | intended |
| `Functions.OverlapJoin(string, string, string)` | `separator` is required; `tail = "end"` stays | none | intended |
| `ForwardOnlyTopTrackerHost.RunAsync(int, IForwardOnlyTracker?, CancellationToken)`, `ForwardOnlyTrackerHost.RunAsync(int, ForwardOnlyTrackerHost.ITracker?, CancellationToken)` | `tracker` is required; the SB0008-free `RunAsync(int, CancellationToken)` takes the short call | none | intended |

The two `RunAsync` rows apply the same rule to an async member marked SB0008 for a defaulted
existential parameter (a protocol a C# class cannot witness): its trim without that parameter used
to be declined for the tie, so a call that never passes a conformer reached the marked member and
warned. They come from `Protocols/ProxyFollowUps.swift` and were never shipped.
The other six come from the fixture `Parameters/OverlappingDefaults.swift`, added with the change; no
other BindingTests member's defaults moved, and since none of the six was ever shipped they are not
counted in the totals below (the generated C# and Swift differ from the previous
generator only in that fixture's types, `PipelineLikeNonisolatedInit` and the wrapper identity).
The same fixture and `OverlappingDefaultTests` cover two neighbouring gains, both additions: a
trimmed initializer beside a same-arity initializer of an unrelated named type
(`OverlapCanvas(OverlapModel)`, `OverlapCanvas(IReadOnlySet<OverlapTone>)`), which the
constructor collision check now separates by the resolved Swift types, and a trim ladder whose
declined trims no longer use up the per-member overload cap (`OverlapLadder.Tune(int,
OverlapStep)`). `PipelineLikeNonisolatedInit()` and `PipelineLikeNonisolatedInit(NonisolatedInitConfig)`
are additions too: the trims of a `nonisolated` initializer on a custom-global-actor class. The
Apple framework bindings were not regenerated for this change, so their rows are not measured here.

A floor takes a contiguous run of call lengths from a member, because C# optional parameters only
admit a contiguous range of argument counts, and the shortest of those calls can be ones no sibling
takes. The pre-release regression run found a third-party initializer pair of that shape, here
with its labels renamed: `init(nonce: [UInt8], extra: [UInt8]? = nil, size: Int = 16, mode: Mode =
.detached)` beside `init(nonce: [UInt8], tag: [UInt8], extra: [UInt8]? = nil, mode: Mode =
.detached)`. A two-argument call reaches both, so both now require their second and third
arguments, and the one-argument call, which only the first takes and which `sdk-v0.20.2` compiled,
failed with CS1729. Such a call now comes back as a trimmed overload (`T(IEnumerable<byte> nonce)`)
whose Swift call leaves the omitted defaults to Swift, for methods, async methods, static members,
initializers and free functions alike (`OverloadDefaultFloor.RecoverableArities`). A call length a
sibling's own Swift declaration also takes stays withheld unless no call fits both, by position or
by name (`(long, int)` and `(int, long)` both take two `int`s; `(int a, bool b)` and
`(bool b, int a)` both take `a: 1, b: true`), so none of the six rows above changes. The two-argument call is the remaining source change for that pair:
positional, it would bind one initializer by C#'s conversion rules alone, whichever the caller
meant, so it now needs the third argument. The fixture's `OverlapSealer(IEnumerable<byte>)`,
`OverlapSealer.Seal(IEnumerable<byte>)`, `OverlapSealer.UnsealAsync(IEnumerable<byte>,
CancellationToken)` and `Functions.OverlapSeal(IEnumerable<byte>)` are these trims; the fixture is
new, so they are additions.

The `any Error` type-argument fix changes three classes of member. `sdk-v0.20.2` projected `any
Error` inside a bound generic as the raw `Swift.Runtime.ExistentialContainer1`, and `AnyError`'s
payload reader borrowed the reference of the value it was read from, so a failure read out of a
`SwiftResult` dangled once the result was disposed.

| Class | Change | Engines affected | Disposition |
|---|---|---|---|
| A closure parameter whose argument is `Result<T, any Error>` (`Action<SwiftResult<T, ExistentialContainer1>>`) | Retyped to `Action<SwiftResult<T, AnyError>>`. In the BindingTests corpus this is 35 API-manifest entries on 15 types and the module, each removed beside its `AnyError` twin; the Apple framework count comes from the batch regeneration. | all | intended (`AnyError` failure arm) |
| A `Result<T, any Error>` return (`SwiftResult<T, ExistentialContainer1>`) | Same retype; the C# signature key does not carry the return type, so the manifest shows no entry for it. | all | intended (`AnyError` failure arm) |
| An `[any Error]` or `[K: any Error]` parameter or return | Bound as `SwiftArray<AnyError>` / `SwiftDictionary<K, AnyError>` through the runtime collection, which sizes each element from the error's own metadata (one boxed reference). A collection projection carries an existential element as the five-word `ExistentialContainer1`, so a member bound through one reads and writes at the wrong stride; the BindingTests corpus had none at `sdk-v0.20.2`, and the Apple framework regeneration names any shipped one. | all | unsafe-before where bound (`any Error` collection fix) |

`AnyError` now copies: the payload reader takes and owns its own retain, and the payload writer
hands the destination a retain of its own, so a failure outlives the `SwiftResult` or collection
it came from and nothing is released twice. Its public members are unchanged.

### Names for members that shared one C# spelling

Six naming fixes, compared against the generator at `3774fa196` on the whole BindingTests corpus:
the public declarations of every generated file match outside the new fixtures, except for the
two changes in the first table. The API-manifest gate reports no removed member and no
retarget. Each fixture below is new, so its members are additions; `Collisions/` holds the Swift
fixtures and the `RuntimeTestsApp` tests that call every member listed.

| Member | Change | Engines affected | Disposition |
|---|---|---|---|
| `OptionsBuilderHost.Builders.DirectionsOptions()` | The form that leaves the block to Swift's default takes the declaration's name. It was `GetDirectionsOptions()`, a `Get` prefix decided from its own empty parameter list. | none | additive-with-obsolete (`GetDirectionsOptions()` forwards to it) |
| `MotionFromTo<TValue>.CreateWithToByTimingIsAdditive(TValue, TValue, MotionTiming, bool)` | `init(to:by:timing:isAdditive:)` shared its C# constructor signature with `init(from:to:timing:isAdditive:)` (`TValue?` and `TValue` are one C# type) and was dropped. The first initializer keeps the constructor. | none | intended (addition) |

`VariadicHolder(IEnumerable<int>)` keeps its constructor: its family's first member, `init(values:)`,
is variadic and has no constructor form, so `init(list:)` keeps the constructor it had.

**Enum cases sharing a base name** (`EnumCaseFamilies.swift`, `EnumCaseFamilyTests`). Swift allows
`case rect(Int)`, `case rect(width: Int)` and `case rect(height: Int)` in one enum. Every member of
such a family took the bare case name, numbered (`Rect3`), and the generated enum declared one
`CaseTag` member several times, so the module did not compile. Each case is now named from its
labels (`RectWidth`, `RectHeight`), and the one unlabeled member keeps the bare name (`Rect`), for
the factory, the `CaseTag` member and the `TryGet` reader. The interface-facts host recorded one
label list per base name, so the unlabeled case was given the last case's labels and its wrapper
built `rect(height:)`; a base name several cases share is now left out of `enumCaseLabels`, and each
case keeps the labels its ABI description prints (facts schema 17). In a non-frozen enum, two cases
with the same base name and payload types share one mangled case symbol, because Swift does not
mangle case labels; no client outside the library can build or recognise either, so the pair is
refused (`AmbiguousEnumCaseSymbol`, two skip markers on `CaseFamilySetting.circle`) and a value of
it reads as an unknown case. Cases whose payload types differ (`ToneLevel`, `ToneGain`) bind. When
labels and types both repeat in other positions (`indexed(row: Int, Int)` beside
`indexed(Int, row: Int)`), each position is named in order (`IndexedWithRowAndInt`,
`IndexedWithIntAndRow`), and a labeled position by its label and type when the label spells a type
(`indexed(int: Int, Int)` → `IndexedWithIntIntAndInt`), never by a number. The one exception is a
sibling case literally named like one of those spellings, which keeps its own name while the
family member it displaces takes the ordinary case-name collision suffix (pinned by a unit test). A payload the binding reads back through a Swift case
pattern (a URL, a collection of them) has no `TryGet` reader on a case that shares its base name,
because Swift has no pattern that names such a case (`CaseFamilyFrozenLink`, two records in the skip
report); its factory and its `CaseTag` member bind.

**Nested types named like generated members** (`GeneratedMemberTypeNames.swift`,
`GeneratedMemberTypeNameTests`). A nested Swift type named `Payload`, `Dispose`, `Tag`, `CaseTag`,
`Buffer` or `PayloadBuffer` collided with the member of that name the binding generates on its
container. The nested type now takes a kind suffix: `PayloadInfo`, `DisposeInfo`, `CaseTagInfo`,
`BufferInfo`, `PayloadBufferInfo`, and `TagKind` for an enum. Only names that collide move: a
non-frozen struct has no `Buffer` member, so its nested `Buffer` keeps its name.

**Subscripts that differ only by labels** (`LabeledSubscriptCollisions.swift`,
`LabeledSubscriptCollisionTests`). A C# indexer carries no labels, so `subscript(key:)` beside
`subscript(attributes key:)` projected to one `this[string]` and the later one was dropped. The
unlabeled subscript keeps the indexer, and a labeled sibling is reached through `Get{Labels}` and
`Set{Labels}` methods (`GetAttributes`, `SetAttributes`, `GetRowColumn`, `GetScaled`). A type with
only labeled subscripts keeps its first one as the indexer, as before. One behaviour change: when
a labeled subscript is declared before the unlabeled one (`LabeledFirstSubscripts`), the indexer
used to read the labeled subscript and now reads the unlabeled one, which is what Swift's
`value[i]` calls; the labeled subscript moves to `GetScaled`. No corpus member was in that position
before this fixture. A protocol subscript requirement with labels is an interface indexer, so a type
whose witness for it binds as named accessors (because an unlabeled sibling holds the indexer) no
longer implements that interface; the indexer would have run the sibling's body. A sibling over an
index type that projects differently has an indexer of its own and does not count. A named accessor
that would take the type's own name, the member name of an enum case the binding emits, or a name a
member already has, refuses the labeled subscript.

**Reduced-arity overloads named from their declaration** (`ReducedArityNames.swift`,
`ReducedArityNameTests`). An overload that leaves a non-constant default to Swift decided its `Get`
prefix from its own shorter parameter list, so `serializingData(flag:count:)` emitted
`SerializingData(bool, nint)` beside `GetSerializingData()`. Every form of a declaration now takes
the declaration's name, and the old spelling stays as an obsolete forwarder unless another member
owns it. Where one did, the old spelling belonged to the overload: `report(detail:)` emitted
`GetReport()` and the sibling `getReport()` was dropped as a collision. `GetReport()` now calls
`getReport()` and the overload is `Report()`; no corpus member was in that position before this
fixture. An `@_spi` sibling is never emitted, so it does not take the old spelling.

**Initializers that differ only by labels on structs projected as classes**
(`NonFailableInitLabelCollision.swift`, `NonFailableInitLabelCollisionTests`). A non-frozen struct
and a frozen struct C# keeps in a managed buffer had no static-factory terminal, so the second of
two label-only initializers was dropped. The first keeps the constructor earlier releases emitted
for it, and each later sibling becomes a `CreateWith{Labels}` factory (`CreateWithSessionSecret`,
`CreateWithCode`). The constructor stays with the initializer that held it, by the same survivor
rule that chose it before: the first declared one the library does not deprecate, unless that one
shares its labels with an initializer outside the family, in which case the first declared; when
that one is variadic, which has no constructor form, the next in the same order. A positional
sibling declared later does not take it, and neither does an `@_spi` or non-public initializer,
which the binding never emits and which takes no factory name either. Classes and frozen blittable structs keep their all-factory
families. A constructor or factory of a struct the binding holds in a heap buffer now allocates
that buffer after converting its arguments and after refusing a simple-enum case the running OS
does not have, so an argument that fails either way leaves nothing behind, and a throwing initializer releases the buffer before the exception: it was allocated
before the call and holds no value, so a non-frozen struct's handle no longer destroys
uninitialized memory when it is finalized, and a frozen struct's raw buffer no longer leaks. Every
such constructor in the binding changes the same way; none changes its signature.

**Overloads that differ only by closure type** (`ClosureOverloadCollisions.swift`,
`ClosureOverloadCollisionTests`). The dedupe key gave every closure parameter the same type, so
`present(from:completion: (Bool) -> Void)` and `present(from:completion: (Int) -> Void)` collided
and the second was dropped as a duplicate. Closure positions are now keyed by their delegate type,
and both bind as `Present(nint, Action<bool>)` and `Present(nint, Action<nint>)`.

| Member | Change | Engines affected | Disposition |
|---|---|---|---|
| `CaseFamilyFrozenRect.Rect`, `RectWidth`, `RectHeight` (factories, `CaseTag` members, `TryGet` readers) | new fixture | none | intended (addition) |
| `CaseFamilySetting.ToneLevel`, `ToneGain` (same three kinds); `circle(radius:)`, `circle(diameter:)` refused | new fixture | none | intended (addition; two skip markers) |
| `CaseFamilyFrozenRect.Summary`, `CaseFamilySetting.Summary`, `TestLibFunctions.MakeCaseFamilyCircle(double)` | new fixture: what the tests read cases back through | none | intended (addition) |
| `CaseFamilyFrozenLink.Link(NSUrl)`, `LinkPrimary(NSUrl)`, `CaseTag`, `Tag`, `Summary`; `TryGetLink`, `TryGetLinkPrimary` refused | new fixture | none | intended (addition; two skip-report records) |
| `GeneratedNameMessage.PayloadInfo`, `TagKind`, `CaseTagInfo`, `DisposeInfo`, `GetPayloadSize()`, `TagMethod(bool)`, `DescribeTag(TagKind)` | new fixture | none | intended (addition) |
| `GeneratedNameHolder.PayloadInfo`, `DisposeInfo`, `Doubled(PayloadInfo)`; `GeneratedNameEnvelope.PayloadInfo`, `Buffer`, `GetBuffer()`; `GeneratedNameRecord.BufferInfo`, `PayloadBufferInfo`, `MakeBuffer()` | new fixture | none | intended (addition) |
| The constructors and stored-value accessors of those nested types and of `GeneratedNameEnvelope` and `GeneratedNameRecord` (`Name`, `Count`, `Size`, `Raw`, `Value`, `Bytes`, `Items`) | new fixture | none | intended (addition) |
| `LabeledSubscriptStore.GetAttributes(string)`, `SetAttributes(string, nint)`, `GetRowColumn(nint, nint)`; `LabeledFirstSubscripts.GetScaled(nint)` | new fixture | none | intended (addition) |
| `ReducedArityNaming.SerializingData()`, `Report()`; `Functions.ReducedArityTotal()` | new fixture | none | intended (addition) |
| `ReducedArityNaming` constructor, `SerializingData(bool, nint)`, `SerializingData(bool)`, `Report(nint)`, `GetReport()`; `Functions.ReducedArityTotal(nint)`, `ReducedArityDefaultSeed` | new fixture | none | intended (addition) |
| `ReducedArityNaming.GetSerializingData()`; `Functions.GetReducedArityTotal()` | new fixture: the old spelling of each | none | additive-with-obsolete |
| `LabelOnlyClientConfig.CreateWithSessionSecret(string)`, `CreateWithToken(string)`; `LabelOnlyFrozenToken.CreateWithCode(string)`, `CreateWithToken(string)` | new fixture | none | intended (addition) |
| The `LabelOnlyClientConfig(string)` and `LabelOnlyFrozenToken(string)` constructors, their `DispatchMarker` and `TrackedTag`; `LabelOnlyInitTracked` (constructor, `Tag`, `LiveCount`); `LabelOnlyInitError` | new fixture | none | intended (addition) |
| `ClosureOverloadPresenter.Present(nint, Action<bool>)`, `Present(nint, Action<nint>)`, its constructor | new fixture | none | intended (addition) |
| `LabeledSubscriptStore` and `LabeledFirstSubscripts` constructors and indexers | new fixture | none | intended (addition) |

The skip-surface baseline gains three markers, all from these fixtures: the two refused
`CaseFamilySetting.circle` cases and `LabelOnlyFrozenToken.tracked`, an `@usableFromInline` stored
property a frozen struct needs and the binding does not expose. The refused `CaseFamilyFrozenLink`
readers are recorded in the skip report only, like every refused enum payload reader.

### Specializations told apart only by their result

A generic method whose type parameter appears only in its result or in a defaulted metatype
argument (`decode<T: P>(_ type: T.Type = T.self, atIndex:) -> T`) binds as one closed member per
conformer, and C# cannot overload those on the result. Each such member is now named by its
conformer, the same token the `From…` factories use (`DecodeSwiftBindingsTestLibVendedFlag(nint)`),
including when only one conformer exists. A specialization whose parameters name the conformer keeps
the Swift name. If a conformer name is still taken by another member, that specialization is
withheld with a `DuplicateSignature` report row; before, all but the first specialization
disappeared without one.

| Member | Change | Engines affected | Disposition |
|---|---|---|---|
| `VendedRow.Decode(nint)` | Became `DecodeSwiftBindingsTestLibVendedTimestamp(nint)`, and the `VendedFlag` specialization it hid is bound as `DecodeSwiftBindingsTestLibVendedFlag(nint)` | none | intended (never shipped: the fixture was added after `sdk-v11.0.0`) |

The fixture `Generics/ResultOnlySpecializations.swift` adds `SheetColumnReader.Read…` for a struct,
a class and a payload-enum conformer; they are additions. No other BindingTests member moved. The
Apple framework bindings were not regenerated for this change, so they are not measured here.

### Task overloads for completion handlers that report an error

A Swift method that returns nothing and reports through a trailing `@escaping` completion handler
of shape `(Error?) -> Void`, `(T?, Error?) -> Void` or `(Result<T, Error>) -> Void` now gets the
`…Async(…, CancellationToken)` overload the other completion-handler shapes already had. At
`sdk-v0.20.2` the generator recognized the first two shapes only under a spelling of `Error` the
parser never produces, so none of them had one; `Result<T, Error>` had no shape at all. The
fixture is `Closures/CompletionErrorShapes.swift`, covered by `CompletionErrorShapesTests`.
Members a module adds to another module's class in an extension get the same overload, as an
extension method beside the callback one (fixture `CrossModule/CrossModuleCompletionShapes.swift`,
covered by `CrossModuleCompletionShapesTests`); the overload yields its name to a member the
extension declares itself.

| Member | Change | Engines affected | Disposition |
|---|---|---|---|
| A Swift method of one of the three shapes above, for example `CompletionErrorShapes.LoadCount(int, Action<nint?, AnyError?>)` | Gains `LoadCountAsync(int, CancellationToken = default)` beside the callback form, which is unchanged. The `Task` settles as Swift's importer reads the same handler: a non-nil error faults it with a `SwiftException` whose message is the error's `String(describing:)`, even when a value arrives beside it (the overload does not dispose that value, which can be the caller's own object; a wrapper made for it is reclaimed by its finalizer); otherwise the value completes it; a nil value with a nil error completes `Task<T?>` with null, and `Task` (the error-only shape) with nothing. A `Result` completes `Task<T>` with its success value; `Result<T?, Error>` completes `Task<T?>` with the value or null (an optional `Any` success, which the runtime unboxes only for a few primitive types, keeps only its callback form). The token follows the completion-handler row under Behaviour changes. A call that passes a lambda still binds the callback form: the new overload has its own `…Async` name and takes no delegate. | all | intended (additive) |
| An extension member a module adds to another module's class whose completion handler the extension path binds (`() -> Void`, `(T) -> Void`, `(Error?) -> Void`, and `(T?, Error?) -> Void` with a class `T`; it binds no `Result` handler and no optional non-class value, so those members have no callback form to add a `Task` to), for example `DependencyServiceSwiftBindingsTestLibExtensions.FetchToken(this DependencyService, int, Action<DependencyToken?, NSError?>)` | Gains `FetchTokenAsync(this DependencyService, int, CancellationToken = default)`, settling as the row above. `ProduceToken`, `ComputeWithCompletion` and `NotifyLabel`, present before this change, gain `ProduceTokenAsync`, `ComputeWithCompletionAsync` and `NotifyLabelAsync`. | all | intended (additive) |

### Members that are no longer virtual

A bound class member is now `virtual` in C# only where Swift lets a subclass override it: an `open`,
non-`final` member of an `open` class, not declared in an extension, or a `public` member that a
subclass in the same Swift module overrides (that subclass's projection needs the slot, and Swift
allows the override inside the module). Every other instance member is non-virtual. Before, every
non-`final` member of a non-`final` class was `virtual`, so a consumer could override a member Swift
closes to other modules, and the override compiled and never ran when Swift called the member.
Actor members are non-virtual too, since an actor cannot be subclassed. Classes stay unsealed:
a C# subclass of a bound class is still supported as a managed peer, and it can override the open
members. A same-module subclass's override keeps the inherited slot as `override`; it is
`sealed override` only where Swift marks the overriding member or its class `final`, as before.
A slot is kept for the overridden member alone, by its Swift identity (name, argument labels,
parameter types, `inout`, `async` and return type), so a sibling overload that differs only in its
labels stays non-virtual. Where C# would bind the
override to a nearer different member of the same C# name (`Root.foo` overridden past a
`Middle.Foo`, or past a property that projects to that name), the overriding member is emitted
`new` and hides it instead: before, it was `override` of the wrong member, which either failed to
compile (CS0505/CS0506) or compiled and ran the subclass's member for calls to the middle class's.
Calls through the root still reach the subclass's member, since Swift dispatches them.

For source, a C# override of a member that lost `virtual` fails with CS0506 ("cannot override
inherited member because it is not marked virtual, abstract, or override"); every call compiles and
reaches Swift as before, which dispatches through its own class hierarchy. The change is also
binary-breaking for a consumer assembly compiled against the previous binding and not rebuilt: a
call through a base-typed reference to a member that lost `virtual` now runs the binding's member
instead of the consumer's override. Rebuilding surfaces that override as CS0506. The SB1004
analyzer still warns on an override of an `open` member, and on an override of a slot kept for a
same-module subclass. The API manifest records no modifiers, so its baseline does not move.

Measured by generating the main BindingTests library with the generator before and after the change
(identical arguments, the same fixture library and lowering evidence) and comparing the modifier of
every public class member: 843 members of 280 classes lost `virtual` (539 methods, 304 properties)
and 56 remain `virtual`. Every member that lost it is not `open` in Swift, apart from three
default-argument overloads of `open` methods of `SelfChainingBuilder`, which call the full-arity
member and so take no slot of their own (the full-arity overloads stay `virtual`). Every member that
remains `virtual` is `open`, or is `public` and overridden by a same-module subclass. The only
`override` modifiers that changed are the eight members of the fixtures for the hiding rule above
(`SubtypeNameLeaf` and `OverrideShadowLeaf`), which are now `new`. By class, with the number of
members:

`AccessConfiguration` (2), `ActorEventStream` (3), `ActorStepper` (4), `ActorVault` (2), `AmountProcessorDriver` (3), `AnchoredMarkedEntity` (1), `Animal` (2), `AnimatedControlBase` (6), `AnyHolder` (1), `ArrayInitHolder` (3), `AsyncClosurePropertySetterHolder` (2), `AsyncClosurePropertySetterOuter` (1), `AsyncClosureRunner` (2), `AsyncDataSource` (2), `AsyncDataWorker` (3), `AsyncGenericContainer` (1), `AsyncImageAnalyzer` (2), `AsyncIntRouter` (3), `AsyncLocalNameCollider` (3), `AsyncOptionalContainerWorker` (3), `AsyncProcessor` (3), `AsyncPropertyMethodCollider` (3), `AsyncService` (1), `AsyncSkipPolicyClosure` (1), `AsyncSkipPolicyExistential` (1), `AsyncTask` (2), `AsyncTopLevelObjCContainerWorker` (3), `AutoWrappedDualMonitor` (3), `AutoWrappedMonitor` (7), `AutoclosureLoweringBase` (1), `BaseEntity` (1), `BclShadowProbe` (5), `BlobPacker` (1), `BoundRecognizerVendor` (4), `BoxKP` (2), `BridgeableValueClosureLab` (24), `BugReproExistentialArrayHolder` (1), `BugReproExistentialItemImpl` (1), `BugReproNonCopyableConsumerDefault` (1), `BugReproOptionalParamNames` (4), `BugReproTupleSubscript` (2), `Buildable` (2), `CCallbackRunner` (2), `CRTPropertyImpl` (1), `CRTRefinedShapeImpl` (1), `CacheConfig` (3), `CallbackArgProjectionLab` (7), `CallbackRouter` (5), `CaptureMemberHost` (24), `CaptureQueuePlayer` (1), `CaptureSessionHarness` (3), `CgcpPlainBox` (2), `ClassBoundConcrete` (1), `ClassHandleBase` (1), `ClassParamDriver` (3), `ClassWithProperties` (3), `ClientCarrier` (2), `ClosureHolder` (2), `ClosureWithExistentialArray` (2), `Codec` (3), `CollectedClosureDelegateHost` (4), `CollectedDelegateHost` (7), `CollectedSyncThrowingDelegateHost` (4), `CollectedThrowingDelegateHost` (4), `CollectionCallbackHost` (5), `CollectionHost` (1), `CollectionProcessor` (2), `CollisionOverrideDerivedSecondDefaulted` (1), `ColumnSpec` (4), `CompletionHandlerLocalNameCollider` (5), `CompletionService` (3), `ConfigLoader` (1), `ConfigStore` (7), `ConstrainedBox` (1), `ConversationManagerHarness` (2), `Counter` (6), `CrossHostSiblingClass` (1), `CrossModuleClosurePropertyDelegateSource` (3), `CrossModuleInheritedDelegateSource` (3), `CrossModuleSkippedMethodDelegateSource` (3), `CrossModuleTransitiveDelegateSource` (4), `CycleTreeNode` (5), `DataArgTransformFactory` (1), `DataBuffer` (3), `DataContainer` (3), `DataLoader` (2), `DataProcessor` (1), `DateRangeDriver` (2), `DeinitTracker` (1), `DelegateFixture` (2), `DelegateHolder` (3), `DelegateImpl` (2), `DerivedLocalNameCollider` (10), `DescriptionPrinter` (1), `DeviceRegistration` (4), `DictionaryBuilderHost` (1), `DirectionHolder` (1), `Dog` (2), `ERTestConcreteItem` (2), `ERTestFactory` (2), `ERTestHolder` (1), `EmptyTip` (7), `EnumPropertyHolder` (3), `EphemeralKeyConsumer` (5), `EventRouter` (5), `EvolvingService` (4), `ExistentialReturnRecoveryHost` (4), `ExplicitObjcSingleton` (2), `FetchResult` (1), `FixedLocalNameCollider` (8), `FoundationOverlayTypedRemapHelper` (1), `FullyObjCExposed` (4), `GateReducedTally` (3), `GatedSignatureHarness` (5), `GenericClass` (3), `GenericMethodHost` (3), `GestureHostBase` (1), `GlobalActorIsolatedClass` (1), `GlobalActorStorageBoundary` (4), `Greeter` (1), `HandlerFactoryRouter` (4), `HeaderMap` (3), `ImageProcessor` (1), `ImageRequest` (1), `ImageTransitionTest` (2), `ImportedCopyingThing` (1), `IndexedStore` (1), `InheritedDelegate3LevelSource` (3), `InheritedDelegateSource` (7), `InheritedDescriptionObject` (2), `InheritedHookObject` (1), `InheritedNonEmptyChildSource` (4), `InheritedOnlyTag` (1), `IntFactoryRouter` (3), `InternalContractConformer` (3), `InternalHolder` (1), `ItemEnqueuer` (4), `KeyPathGenericContainer` (1), `KeyValueStore` (4), `KeywordMemberRouter` (3), `KeywordNamedBytesCounter` (2), `LabelableRenderableHolder` (2), `LabeledBuffer` (1), `LabeledItem` (2), `Ledger` (4), `LifecycleKernel` (5), `LinkedNode` (1), `LocalChildEntity` (2), `LocalGrandchildEntity` (1), `LocalizedBanner` (2), `MainActorService` (4), `MainActorViewModel` (5), `MarkerVendor` (1), `MinimalOptionalConformer` (2), `MixedEmittability` (7), `ModeProcessor` (3), `MultiInitClass` (4), `MultiPATCombiner` (1), `MultiProtocolEntity` (2), `MultiShapeRouter` (11), `MutableBox` (1), `MutableClass` (2), `NativeThunkReceiver` (2), `NestedConfigStore` (6), `NestedHostClass` (1), `NestedProtoOuter` (2), `NodeWithParent` (3), `NumericDataLoader` (5), `ObjCAnnotated` (4), `ObjCAsyncSelf` (2), `ObjCBoundVendor` (4), `ObjCClassParamDriver` (4), `ObjCReverseWeakSinkHarness` (3), `ObjCShapeBox` (4), `OnboardingFlow` (1), `OpenBaseClass` (2), `OperationOutcomeFactory` (4), `OptionalFoundationValueBox` (8), `OptionalHandlerFactory` (1), `OptionalReferenceClosureArbiter` (2), `OptionalStringHolder` (1), `Outer` (1), `OverloadForwardHost` (2), `OverrideHost` (2), `OwnedResource` (3), `ParentContextOpenBox` (1), `PathResolver` (2), `Pipeline` (2), `PointProcessor` (4), `ProcessingPipeline` (2), `Processor` (1), `PropertyBag` (2), `PropertyMethodCollider` (3), `PropertyMethodControl` (2), `ProxyLifetimeHarness` (3), `Puppy` (2), `RaceDelegateHost` (7), `RangeBox` (1), `RecordCount` (1), `RecordSize` (1), `RecordTag` (1), `RecordTagChild` (1), `RecordTagMiddle` (1), `RecordingFirstConformer` (2), `RenderableHolder` (2), `RequestBuilder` (8), `ReservedRegistry` (2), `ResourceOwner` (3), `ResultParameterCollider` (2), `ResultPayload` (1), `ResultReturnTest` (5), `RetainingCollidableVendor` (2), `RetryingKeyConsumer` (5), `ReverseInvariantHarness` (4), `ReverseUnownedSlotHarness` (2), `ReverseWeakSinkHarness` (5), `RoomActivityHarness` (3), `Scope` (1), `SearchService` (2), `SelectorTarget` (5), `SelfChainingBuilder` (10), `SessionController` (2), `SetterOnlyCallbackHolder` (2), `ShadowStack` (2), `ShapeHolder` (2), `SharedState` (4), `SimdDefaultCtorHolder` (4), `SimdNoDefaultCtorHolder` (3), `SimpleDescribable` (1), `SimpleModel` (2), `SimpleNSObject` (2), `SimpleRowAdapter` (2), `SliceProcessor` (1), `SpecialItem` (1), `StaggeredAvailabilityHarness` (5), `StringArgTransformFactory` (1), `StringOwnershipCallbackReceiver` (2), `StringSupplierHolder` (2), `StrongNodeA` (3), `StrongNodeB` (3), `SubtypeNameMiddle` (5), `SubtypeShape` (2), `SubtypeToken` (1), `SyntheticDefaultCollider` (1), `SyntheticParamCollider` (8), `TagBatchDriver` (3), `TaskRunner` (4), `TeamRoster` (2), `TestNSObservable` (3), `ThrowingIntRouter` (2), `ThunkedStrongPropertyHost` (3), `TimestampedBlob` (2), `Token` (1), `TrackedContainer` (4), `TrackedObject` (4), `TransformFactory` (1), `TransformHolder` (3), `TreeNode` (2), `TupleOfClassParamHost` (2), `TypeContainer` (2), `TypeFactory` (1), `TypedBufferReader` (4), `TypedPointerRenderNode` (3), `URLContainerTestHelper` (11), `URLRequestTestHelper` (8), `URLTestHelper` (8), `UnderscoreLabelTarget` (1), `UnsupportedClosureArrayOfExistentialReturn` (2), `UnsupportedClosureInoutParam` (1), `UploadCoordinator` (5), `UrlPrefetcher` (4), `ValueAnimal` (4), `Vault` (2), `WelcomeTip` (7), `WitnessIndexConformer` (2), `WorkItem` (3), `WrapperCohesionBase` (5), `ZeroWitnessClosureHost` (3), `ZeroWitnessParameterSink` (7), `ZeroWitnessPropertyHolder` (7)

Disposition for all of them: intended. They are not counted in the totals below, which count
members removed, reshaped, skipped or guarded. `SwiftBindings.Apple` and the Apple framework
bindings were not regenerated for this change; their classes follow the same rule.

### Constrained-extension and closure-bridge method names, keyword-pinned extensions

Two emitters named methods with plain PascalCase rather than the shared method-name rule every
other emitter uses: the constrained-extension emitter (`extension Box where T == X`, bound as
`…Extensions` classes of extension methods) and the protocol-extension closure bridge. Both now
take the shared name (a zero-argument noun that returns a value takes `Get`; a name a sibling
property's accessor holds takes the collision rename; `Dispose` becomes `DisposeSwift`; a member
named like its type takes `Get`). Where a name a shipped binding declared changes, the former
spelling stays as an `[Obsolete]`, `[EditorBrowsable(Never)]` forwarder. A closure-bridge member
whose PascalCase name collided with a property or with its own type never compiled (CS0102,
CS0542), so it has no former name. A constrained extension pinned to a type C# spells with a
keyword (`where T == Int`, bound as `Box<nint>`) used to keep only its statics, although nothing
stops a parent with no C# constraint from closing over `nint`; its instance members now bind, under
the shared name only, since they had no former one. On a parent whose C# type parameter keeps a constraint they are still withheld, now with
an `UnsatisfiedGenericConstraint` report row (the row used to claim they were emitted as extension
methods). Fixtures: `Generics/PrimitivePinnedExtensions.swift` (`PrimitivePinnedExtensionTests`) and
the `PExtNaming` protocol in `Protocols/ProtocolExtensionClosures.swift`
(`ProtocolExtensionClosureTests`).

| Member | Change | Engines affected | Disposition |
|---|---|---|---|
| `SwiftBindingsTestLib_DBundle05Container_SwiftBindingsTestLib_DBundle05SpecKeyAExtensions.DefaultAlphaRank()`, `…SpecKeyBExtensions.DefaultBetaRank()` | Became `GetDefaultAlphaRank()` and `GetDefaultBetaRank()` | none | additive-with-obsolete (`DefaultAlphaRank()` and `DefaultBetaRank()` forward to them) |
| A protocol-extension closure-bridge member named `dispose`, for example `PExtNamingHost.Dispose(Action)` | Became `DisposeSwift(Action)`, as `dispose` is named on every other path | none | additive-with-obsolete (`Dispose(Action)` forwards to it) |
| `KeywordShelf<KeywordShelfItem>` extensions `_lock()`, `_default()` | Became `Get_lock()` and `Get_default()`, as a zero-argument `lock()` is named on every other path | none | intended (never shipped: added after `sdk-v11.0.0`) |
| Theme-bridge accessors for a property of a SwiftUI theme class that is outside the module's public interface (`@usableFromInline internal`, `@_spi`), and for a theme whose class or singleton is | No longer generated. The bridge's Swift named a member the bridge module cannot see, so it did not compile. | none | unsafe-before (the bridge failed to build) |
| `PrimitivePinBox<nint>` extensions `GetTripled`, `GetQuadrupled`, `ResetCount`; `PrimitivePinBox<SwiftString>` extensions `GetCaption`, `GetHeadline` (the `T == String` control, which closes over a wrapper type and bound before); `PrimitivePinEquatableBox<nint>` extensions `GetDoubledRaw`, `GetHalvedRaw` | new fixture: instance members of keyword-pinned extensions | none | intended (addition) |
| The statics `GetUnitStride()`, `GetEquatableUnit()`, `GetLabeledUnit()`; `PrimitivePinBox`, `PrimitivePinEquatableBox`, `PrimitivePinLabeledBox` with their constructors and `Raw`; `IPrimitivePinLabeled`; `nint.GetPinLabel()`; `MakeIntPrimitivePinBox`, `MakeStringPrimitivePinBox`, `MakeIntPrimitivePinEquatableBox` | new fixture | none | intended (addition) |
| `Headline`, `UnitStride`, `EquatableUnit`, `LabeledUnit` on the same extension classes | new fixture: the plain-PascalCase spelling of each member that is not a keyword-pinned instance member | none | additive-with-obsolete |
| `PrimitivePinLabeledBox<nint>` instance members `labeledRaw`, `labeledTwice` | new fixture: withheld (`IPrimitivePinLabeled` constrains the C# type parameter and `nint` does not implement it) | none | intended (two skip markers and two report rows) |
| `PExtNamingHost.TallyMethod(Action)`, `GetPExtNamingHost(Action)`, `RunNamed(Action)`, `Tally`, its constructor | new fixture | none | intended (addition) |

The Apple framework bindings were not regenerated for this change; every constrained-extension
method and closure-bridge member they declare follows the same rule, with a forwarder wherever the
name changes.

## SwiftBindings.Runtime

`nuke pack --version 0.21.0-dev` diffs the Runtime against `SwiftBindings.Runtime 0.20.2` from
NuGet with ApiCompat; the pack passed. A metadata listing of the public surface of both packages
agrees, identically on all five target frameworks (`net10.0` and the iOS, Mac Catalyst, macOS and
tvOS frameworks): 0 members removed, 38 added.

| Added type | Added members |
|---|---|
| `SwiftTransitionFacts` (flags enum) | `None`, `SelfRegister`, `SpecialBeforeArguments`, `LoweredSignature`, `ReverseCallback`, `FunctionPointerSelfRegister`, `FunctionPointerSpecialBeforeArguments`, `FunctionPointerLoweredSignature` |
| `SwiftTransitionGuard` | `IsSupported`, `EnsureSupported`, `ThrowIfUnsupported`, `UnsupportedFacts` |
| `SwiftTransitionUnsupportedException` | `Facts`, `RefusedFacts`, `Member`, `Runtime` |
| `SwiftLoadContextConflictException` | `Registration`, `OwnerAssembly`, `OwnerLoadContext`, `RefusedAssembly`, `RefusedLoadContext` |
| `NativeRegistrationOwnership` | `ClaimModule` |
| `SwiftProtocolRegistry` | `Register`, `RegisterObjC`, `Retarget<T>` |
| `SwiftReverseContext` | `Create`, `Release` |
| `Marshalling.SwiftBoolMarshaller` | `ConvertToManaged`, `ConvertToUnmanaged` |

`NativeRegistrationOwnership`, `SwiftProtocolRegistry`, `SwiftReverseContext` and
`SwiftBoolMarshaller` are called by generated code; the others are consumer-facing.

The Objective-C protocol existential fix adds two members to `InteropServices.SwiftMarshal`, both
called by generated code. `ObjCPeerFromBorrowedPayload<T>` (a borrowed `@objc` argument resolves to
its existing managed peer) ships on all five target frameworks; on `net10.0`, which has no
Objective-C runtime, it skips the peer lookup and always builds the wrapper.
`ObjCNativeFromPayload<T>` (an existential of a protocol declared in Objective-C resolves to the
object's own bound class before the platform's protocol wrapper) ships on the four Apple target
frameworks only. Nothing is removed.

The check that a C# enum value names a case of its Swift enum adds one member,
`SimpleEnumCaseCodecs.RequireCase<TEnum>`, called by generated code (`[EditorBrowsable(Never)]`), on
all five target frameworks. Nothing is removed.

### C# override dispatch for open classes (issue #52)

Swift's own calls of an `open` member now reach a C# subclass's override, for the members whose
shape the generated bridge supports. It adds public runtime surface, changes no existing member's
signature and removes nothing:

| Added type | Added members | Called by |
|---|---|---|
| `SwiftOverrides` | `KeepAliveUntilDisposed` | consumers (opt-in: keeps an object whose overrides Swift calls alive until `Dispose`) |
| `InteropServices.SwiftOverrideRegistry` | `Activate<TRoot>`, `TryAdmit`, `IsOverridden` | generated code |
| `SwiftDispatchedOverridesAttribute` | constructor, `Members` | generated code (read by the SB1004 analyzer) |
| `SwiftClassHandle<T>` (existing) | `IsOverrideBridged` | generated code |

`SwiftProtocolRegistry.Register` and `RegisterObjC` gain a `DynamicallyAccessedMembers` annotation
on their proxy-type parameter (the trimmer now keeps a registered proxy's type initializer); the
signatures are otherwise unchanged.

Behaviour that changes for existing bindings:

- Constructing a C# subclass of an eligible bound class (same-module, top-level, pure-Swift,
  non-generic `open` class) that overrides a dispatched member allocates a generated Swift
  subclass instead of the bound class. Constructing the bound class itself is unchanged.
- Dispatched members: synchronous, non-throwing `open` instance methods and `open` instance
  properties (both accessors or neither) whose parameters and result are scalars, `String`, a
  bound pure-Swift class of the same module, or an optional of one of these. Members and
  initializers with default arguments, and overrides of a defaulted member, are dispatched too.
  Everything else stays forward-only, and SB1004 keeps
  warning about overrides of it; the bound class's `SwiftDispatchedOverridesAttribute` lists the
  dispatched members, each qualified by the class declaring it (`Lib.Host.Transform(System.Int32)`),
  and the constructors that allocate the generated subclass. SB1004 no longer warns about an
  override of a listed declaration in a class built through a listed constructor. The qualification
  keeps apart two members of one chain that share a C# name and parameters, where a bound subclass
  declares its member `new`: an override of the hiding member is not covered by the hidden one's
  entry.
- A Swift override that C# emits `new` (C# lookup reaches a nearer, different member of the same
  C# name first) is dispatched in the slot Swift's vtable gives it, the slot of the member it
  overrides: Swift's calls of that member reach a C# override of the `new` member. A C# call typed
  as the hidden ancestor member runs Swift's implementation, as C#'s hiding rule says, not the C#
  override of the hiding member.
- Swift calling an override after the C# object was collected without `Dispose` ends the process
  with a message naming the member and the remedy (`Dispose`, or `KeepAliveUntilDisposed`). After
  `Dispose`, Swift's calls run Swift's implementation. So do the calls Swift's deinitializers make
  once the C# object was the instance's last owner, whether it was disposed or finalized.
- `Dispose` while Swift is running one of the object's overrides, on another thread or from inside
  the override itself, does not wait for it. Swift's later calls run Swift's implementation at
  once, and Swift handing the instance back yields a new wrapper. Each running override holds a
  reference on the object's handle, as a member call in progress does. The handle therefore stays
  open, and the Swift reference is released once, when the last of them returns. Until then the
  override's own calls on the object work, its `base` calls included. As with any `SafeHandle`
  held by a call in progress, a call on the disposed object from another thread in that interval
  also still runs. Once the reference is released, such calls throw `ObjectDisposedException`.
- A subclass constructor that reaches a bridge-allocating constructor through its generated `int`
  or `uint` convenience overload builds a dispatching instance, and SB1004 accepts it as such.
- A property Swift declares as `Int` or `UInt` (or `Int?`, `UInt?`) is dispatched through the
  `int` or `uint` (`int?`, `uint?`) the binding projects it as. A value Swift assigns that the C#
  type cannot hold fails the checked conversion the property's getter already uses, and in a call
  from Swift that ends the process.
- A `String` Swift passes an override arrives as a managed copy; one the override returns is
  handed to Swift, which owns it. A Swift `nil` arrives as `null`, and `null` returned for an
  optional reaches Swift as `nil`. An override that returns `null` for a non-optional `String`
  ends the process with a message naming the member.
- A shorter C# overload the binding projects for a defaulted parameter reaches the override
  through Swift's dynamic dispatch, as Swift's own call that omits the argument does, and a shorter
  constructor allocates the generated subclass too. An override that calls a shorter overload of
  itself through `base` reaches itself again, as any C# override does when its base class's
  overload forwards to the virtual member; `base` with every argument reaches Swift's
  implementation.

In the BindingTests corpus, 19 classes get a bridge: the new `ClassOverrideDispatch.swift` fixture
(`OverrideHost`, `OverrideHostChild`, `OverrideCounter`, `OverrideGauge`, `OverrideFarewell`, and
the `OverrideShadowRoot`/`Middle`/`Leaf` chain whose leaf's overrides are `new`), `SubtypeCircle`,
and 10 existing open classes of the collision fixtures, whose C# overrides Swift did not reach
before.

Widening the dispatched shapes to `String`, optionals and default arguments adds 11 more: the
fixture's `OverrideLabeler` and `OverrideLabelerChild`, and 9 existing open classes
(`Animal`, `MarkerCompositionAsset`, `OpenBaseClass`, `SubtypeNameRoot`, `SubtypeNameMiddle`,
`SubtypeShape`, `CollisionOverrideDerivedSecondDefaulted`, and the dependency module's
`DependencyBaseEntity` and `DependencyMidEntity`). No member's signature or virtual-ness changes;
the API manifest only gains the fixture's new members.

### Carriers for `any Encodable` and `any Decodable`

A Swift `any Encodable` or `any Decodable` value (a result, an optional result, a protocol
requirement's result, or a value passed back to Swift) is now held by a runtime class instead of
`object`. Additive: nothing is removed or reshaped.

| Added type | Added members | Called by |
|---|---|---|
| `SwiftEncodableExistential` | constructors `(ExistentialContainer1, bool ownsContainer = false)` (generated code), `(ISwiftEncodable)` and `(ISwiftEncodable, ProxyImplOwnership)` (always throw `NotSupportedException`), `IsDisposed`, `Dispose`, `GetTypeMetadata`, `NewFromPayload`, `PayloadConstructionSemantics`, `MarshalToSwift`, `GetProtocolConformanceDescriptor<TProtocol>` | generated code; consumers hold it as `ISwiftEncodable` and dispose it |
| `SwiftDecodableExistential` | the same members over `ISwiftDecodable` | generated code; consumers hold it as `ISwiftDecodable` and dispose it |

Both implement their marker interface, `ISwiftObject` and
`ISwiftExistentialConvertible<ExistentialContainer1>`, and are registered with
`SwiftProtocolRegistry` under the standard library's protocol descriptors, so a value of a protocol
refining either one passes where `any Encodable` or `any Decodable` is expected. A carrier built
from a Swift result owns its value and releases it on `Dispose` or when finalized; a copy made
through a generic container (`SwiftOptional<SwiftEncodableExistential>`) holds its own reference.

## SwiftBindings.Apple

`apple-v26.2.9` from NuGet against the branch's `26.2.10-dev` pack: the public surface is identical
on all four target frameworks (iOS, Mac Catalyst, macOS, tvOS; 123 entries each), 0 removed and
0 added. The packed residual-guard check finds no hazardous import in any copy.

## Apple framework bindings

RealityFoundation, RealityKit, MusicKit and AppIntents were regenerated for iOS on this tree and on
`sdk-v0.20.2` (the same SDK and Xcode for both), and each output's compiled assembly listed member
by member. The candidate is compared in its shipped state: the wrapper is compiled, the module's
lowering receipt collected and the bridges routed, as a package build does. Each assembly was
censused with `swift-transition-gate` and its residual-guard summary. The member counts are the
candidate after the overload-pinning fixes below; before them RealityFoundation lost 19 members and
MusicKit 6. All four modules were regenerated, routed and compiled again on the branch with the
packaging-blocker fixes: no member was removed against the earlier census, RealityFoundation gained
`PhotogrammetrySession(NSUrl)` and the four `FromToByAction` factories, MusicKit the five
`ApplicationMusicPlayer.Queue` factories, and the guarded members are unchanged. The removals are
exactly the rows below that are not marked fixed.

| Module | Public members, sdk-v0.20.2 | Public members, branch | Added | Removed | Guarded, shipped (unrouted) | Skip markers cleared | Markers gained |
|---|---|---|---|---|---|---|---|
| RealityFoundation | 5642 | 5705 | 77 | 14 | 4 (27) | 27 | 0 |
| RealityKit | 294 | 294 | 1 | 1 | 0 (1) | 1 | 0 |
| MusicKit | 2240 | 2245 | 6 | 1 | 0 (1) | 3 | 0 |
| AppIntents | 1798 | 1802 | 7 | 3 | 8 (29) | 32 | 0 |

The additions are mostly specializations the generator now reaches: 57
`Entity.ComponentSet.Set(<Component>)`, `TextureResource` loaders, five MusicKit
`MusicItemCollection` factories and two AppIntents `IntentDonationManager.DonateIntent` forms, plus
generic `!0` properties such as `IntentParameter<T>.WrappedValue`.

A non-optional `any P & Q` that cannot project to one interface still projects to `object`, as it
did at `sdk-v0.20.2`, but now carries `[UnsupportedSwiftType]` and a SWIFTBIND023 report row instead of
passing unmarked. In SwiftUI that marks eight members (`any Commands` ×5, `any ToolbarContent`,
`any Widget`, `any IteratorProtocol` compositions). No signature changes, and a composition of one
protocol with marker protocols (`any P & Sendable`) keeps the interface it already had. Disposition:
intended.

### Members public in sdk-v0.20.2 that are now removed or guarded

| Module | Member | Reason | Engines affected | Disposition |
|---|---|---|---|---|
| RealityFoundation | `Entity.ComponentSet.Has(object)`, `Remove(object)` | The parameter is `any Component.Type`, an existential metatype `sdk-v0.20.2` passed as a five-word existential container; Swift expects metadata and a witness table, so every call passed garbage. Now skipped as an unsupported placeholder type. | all | unsafe-before (c0f36040); a metatype projection is post-release |
| RealityFoundation | `SystemDependency.After(…)`, `Before(…)`, `TryGetAfter(…)`, `TryGetBefore(…)` | Enum cases with an `any System.Type` payload, same representation error. | all | unsafe-before (c0f36040) |
| RealityFoundation | `ComponentEvents.{DidActivate, DidAdd, DidChange, WillDeactivate, WillRemove}.ComponentType` (5 getters) | `any Component.Type` result, same representation error. | all | unsafe-before (c0f36040) |
| RealityFoundation | `PhotogrammetrySession.Request.TryGetModelFile(…)` | A `URL` payload in a multi-value case: the extractor handed Objective-C an unbridged Swift storage word. Now skipped because the case's payload bridge does not return a multi-value payload. | all | unsafe-before (137e9592) |
| RealityFoundation | `FromToByAction<Transform>` factories `FromRealityFoundationTransform(Transform)` and `(Transform, Transform)` | The default-omitting call `FromToByAction<Transform>(to:timing:isAdditive:)` is also taken by `init(to:by:mode:timing:isAdditive:)` from `extension FromToByAction where Value == Transform`, so the wrapper could run a different Swift initializer than the one it names. The full forms remain. | all | intended (25909710) |
| RealityFoundation | `FromToByAction<JointTransforms>` factories `FromRealityFoundationJointTransforms(JointTransforms)` and `(JointTransforms, JointTransforms)`; `FromToByAction<BlendShapeWeights>` factories `FromRealityFoundationBlendShapeWeights(…)` ×2 | Declined for the same rival, which exists only where `Value == Transform` and so cannot take a call on these specializations. | all | regression, fixed on this branch: a sibling that pins a type parameter to another concrete type is not a rival of a specialization (`SwiftOverloadCallPinning.PinsAnotherSpecialization`, fixture `PinnedTransition`) |
| RealityFoundation | `PhotogrammetrySession(NSUrl)` | The default-omitting form of `init(input: URL, configuration: = .init())` is declined because `init<S: Sequence>(input: S, configuration:) where S.Element == PhotogrammetrySample` is counted as a rival. `URL` is not such a sequence, so Swift resolves the call to the URL initializer. The full `PhotogrammetrySession(NSUrl, Configuration)` remains. | all | regression, fixed on this branch: a generic sibling whose parameter takes the argument is not a rival when the argument's type provably lacks a protocol the parameter requires. `URL`'s record in `FoundationDatabase.xml` now carries a closed conformance claim, checked against the installed SDKs by `ClosedConformanceSdkAuditTests` (`SwiftOverloadCallPinning.RejectsAsTypeParameter`, fixture `PinnedUrlOrSequenceSession`). Confirmed present in the regenerated RealityFoundation. |
| RealityKit | `ARView.LayerClass` | `class var layerClass: AnyClass`, an existential metatype returned as a five-word container. | all | unsafe-before (c0f36040) |
| MusicKit | `ApplicationMusicPlayer.Queue` factories `FromSwiftSwiftArrayMusicKit{Album,Playlist,Song,Track}…(SwiftArray<…>)` and `FromMusicKitApplicationMusicPlayerQueueEntries(…)` | `ApplicationMusicPlayer.Queue` repeats `MusicPlayer.Queue`'s `required init(for:startingAt:)` and `init(_:startingAt:)` as overrides, but the pinning replay compared their result types (each initializer returns its own class) and kept the superclass initializer as a rival. | all | regression, fixed on this branch: an overriding initializer hides the one it overrides whatever its result type (fixture `PinnedInitDerived`) |
| MusicKit | `MusicCatalogSearchSuggestionsRequest.Create(string)` | Became `new MusicCatalogSearchSuggestionsRequest(string)`: the default-omitting form of `init(term:includingTopResultsOfTypes:)` is now bound as a constructor. The full initializer is skipped (its parameter is `[any MusicCatalogSearchable.Type]`, c0f36040). | all | intended; source-breaking rename, noted in the release notes |
| AppIntents | `IntentDonationMatchingPredicate.IntentType(object, EntityIdentifier)` | `any AppIntent.Type` parameter passed as a five-word container. | all | unsafe-before (c0f36040) |
| AppIntents | `EntityIdentifier.EntityType` | `any AppEntity.Type` result, same error. | all | unsafe-before (c0f36040) |
| AppIntents | `IAppIntentsPackage.IncludedPackages` | A static interface member typed with an existential-metatype array; `sdk-v0.20.2` emitted it as a stub that always threw. | none (it never ran) | intended |
| RealityFoundation | `Entity.PlayAudio(AudioGeneratorConfiguration, Func<…>)`, `PrepareAudio(…)` | Guarded, shape `ReverseCallback`: no native bridge carries a Swift-convention callback yet. Already marked `SB0001` at `sdk-v0.20.2`. Two new overloads without the configuration are guarded the same way. | CoreCLR interpreter x64 | refused-pre-native; recovers with a reverse-callback bridge template |
| AppIntents | `AppShortcutParameterPresentationSummaryString` and `…TitleString`: `.ctor(StringInterpolation)`, `.ctor(string)`, and their `StringInterpolation` `.ctor(int, int)`, `.ctor(nint, nint)` (8) | Guarded, shape `LoweredSignature`: the bridge plan is refused because whether `τ_0_2: IntentParameter<τ_0_1>` takes a witness table is not known. | CoreCLR interpreter x64 | refused-pre-native; recovers with a bridge plan once that generic requirement is modelled |

The release checkpoint's census of every other shipped Apple framework package (below) adds these
rows:

| Module | Member | Reason | Engines affected | Disposition |
|---|---|---|---|---|
| ProximityReader | `PaymentCardTransactionRequest.TransactionAmountDescription.TryGetInstallment(PaymentCycle&, NSDecimalNumber&, nint&)` | A `Foundation.Decimal` in a multi-value case payload: `sdk-v0.20.2` read the Swift value as an Objective-C object pointer. Now skipped ("stored as Swift values, not as the Objective-C objects"), the `TryGetModelFile` cause. | all | unsafe-before (137e9592) |
| TipKit | `TipGroup.CurrentTipUpdates` | `some AsyncSequence<any Tip, Never>` was projected as `object`: an existential container copied as raw bytes and never destroyed, so each read leaked one owned value and the result could not be iterated. Now skipped as an async stream with an unsupported element. | all | unsafe-before (4dd967ff) |
| TipKit | `TipUIView.FromTipKitAnyTip(AnyTip)` | The specialization of the `@_disfavoredOverload` generic `init(_ tip: some Tip, …)`; its wrapper's call resolved to the favored `init(_ tip: any Tip, …)`, so it never ran the declaration it named. Refused by call pinning and recorded in the emission report's `suppressedAmbiguousOverloads`. The same initializer is `new TipUIView(ITip)`, which `AnyTip` implements, with the same availability. | all | intended (fec82d1b) |
| TipKit | `Tips.OptionsBuilder.BuildFinalResult(IgnoresDisplayFrequency)`, `(MaxDisplayCount)`, `(MaxDisplayDuration)` | Specializations of `buildFinalResult(_: some TipOption)`, whose generic wrapper the verify-recover loop withdraws at both points. Each specialization is now emitted inside its generic method's recovery unit, so withdrawing the method takes them with it; at `sdk-v0.20.2` they were sound (sole overload, no defaults, correct marshalling) and stayed. The skip report names only the generic method. Result-builder plumbing Apple hides from its documentation. | all | regression, open (262ad429): a withdrawn generic method withdraws its sound specializations, without a report row for them |
| FamilyControls | `FamilyActivitySelection.ApplicationTokens`, `CategoryTokens`, `WebDomainTokens` | The element types are typealiases (`ApplicationToken` = `Token<Application>`, …) inside `Set<…>`, which the `-dump-sdk` dump prints by their alias names. The alias stayed unresolved, and the elements were carried as `SwiftObjectKey<…>`, the carrier for a one-object-reference type such as an Objective-C class, which the resilient struct `Token<Kind>` is not. The elements are now `Swift.ManagedSettings.Token<Application \| ActivityCategory \| WebDomain>`, the type the Apple supplement binds for these aliases. | all | intended |
| RealityFoundation | `LowLevelInstanceData.WithTransforms(object?)`, `WithMutableTransforms(object?)`, `ReplaceMutableTransforms(object?)` | `[Obsolete]` stubs that always threw: the callback's `simd.float4x4` stayed an unresolved typealias. The alias now resolves to `simd_float4x4`, and each member takes an `Action<UnsafeBufferPointer<Matrix4x4>>` or `Action<UnsafeMutableBufferPointer<Matrix4x4>>`. | none (they never ran) | intended |

Resolving typealiases in every position of a `-dump-sdk` type (generic arguments, function types,
tuples, optionals, nominals reached through an aliased qualifier) also binds members that were
skipped: AppIntents 22, RealityFoundation 13, TipKit 12, RoomPlan 8, MusicKit 3, StoreKit 3 and
ActivityKit 1. The same Xcode 27.2 census found no other member removed or reshaped; the parameter
renames it found are listed below.

On iOS the CoreCLR interpreter x64 is a .NET 11 Debug app on an x86_64 simulator; no .NET 10
engine refuses any of these members. No member was withdrawn, apart from the three TipKit
specializations above.

The Objective-C protocol existential fix reshapes these members. A parameter or result typed with a
protocol declared in Objective-C (`any MTLTexture`, `any UIPopoverPresentationControllerDelegate`)
is one object pointer, with no witness table and no Swift protocol descriptor. `sdk-v0.20.2` did not
recognise such a protocol, typed the member `object` and marshalled it as a five-word Swift
existential container: every argument threw `InvalidCastException` (a platform object is not a
Swift existential conformer) and every result was read as a five-word container where Swift
returns one object pointer. Each member now
takes or returns the platform's interface (`Metal.IMTLTexture`) and passes the object's handle. The
retyped member list comes from the branch generator over the iOS 26.2 SDK; the `object` shape was
confirmed member by member in the shipped `SwiftBindings.Apple.RealityFoundation 26.2.16` and
`SwiftBindings.Apple.RealityKit 26.2.5` assemblies. No shipped TipKit assembly was available to
check, so its row rests on the mechanism alone.

| Module | Member | Reason | Engines affected | Disposition |
|---|---|---|---|---|
| RealityFoundation | `LowLevelTexture.Read()`, `Replace(…)`; `LowLevelBuffer.Read(…)`, `Replace(…)`; `LowLevelInstanceData.Read(…)`, `Replace(…)`; `LowLevelMesh.Read(nint, …)`, `Read(int, …)`, `Replace(nint, …)`, `Replace(int, …)`, `ReadIndices(…)`, `ReplaceIndices(…)` (12) | `object` → `IMTLTexture` / `IMTLBuffer` result and `IMTLCommandBuffer` parameter. | all | unsafe-before (Objective-C protocol existential fix) |
| RealityFoundation | `CustomMaterial.GeometryModifier` and `.SurfaceShader`: `.ctor(string, object)`, `Library`; `MaterialFunctionProxy.Library` (5) | `object` → `IMTLLibrary`. | all | unsafe-before (Objective-C protocol existential fix) |
| RealityFoundation | `PostProcessEffectContext<T>.Device`, `SourceColorTexture`, `SourceDepthTexture`, `TargetColorTexture` (4) | `object` → `IMTLDevice` / `IMTLTexture`. | all | unsafe-before (Objective-C protocol existential fix) |
| RealityFoundation | `RealityRenderer.MetalEventAction.Event`, `Wait(…)`, `Signal(…)`; `RealityRenderer.CameraOutput.Descriptor.SingleProjection(…)` (4) | `object` → `IMTLEvent` / `IMTLTexture`. | all | unsafe-before (Objective-C protocol existential fix) |
| RealityFoundation | `TextureResource.Copy(…)`, `CopyAsync(…, Action<AnyError?>)`, `CopyAsyncAsync(…)`; `TextureResource.Drawable.Texture`; `TextureResource.Contents.MipmapLevel.Mip(…)` (4 overloads); `TextureResource.Contents.Slice.GetSlice(…)` (3 overloads) (11) | `object` → `IMTLTexture` / `IMTLBuffer`. A fifth `Mip` overload is new. | all | unsafe-before (Objective-C protocol existential fix) |
| RealityFoundation | `TextureResource.CopyAsync(object, CancellationToken)` | The Swift `async` form of `copy(to:)`. An `@objc` protocol existential cannot cross an async member, so it is now skipped like a Swift-declared `@objc` one; the completion-handler form above remains. | all | unsafe-before (Objective-C protocol existential fix) |
| RealityKit | `ARView.PostProcessContext.Device`, `CommandBuffer`, `SourceColorTexture`, `SourceDepthTexture`, `TargetColorTexture`, `.ctor(…)` (6) | `object` → `IMTLDevice` / `IMTLCommandBuffer` / `IMTLTexture`. | all | unsafe-before (Objective-C protocol existential fix) |
| TipKit | `TipUIPopoverViewController.PresentationDelegate`, `SourceItem`, `.ctor(ITip, …, Action<…>)` (3) | `object` → `IUIPopoverPresentationControllerDelegate` / `IUIPopoverPresentationControllerSourceItem`. | all | unsafe-before (Objective-C protocol existential fix) |

The same fix adds conformance interfaces, which removes nothing: a Swift class that declares a
conformance to a protocol declared in Objective-C now lists the platform interface
(`ARView : …, IARSessionProviding, IUIGestureRecognizerDelegate`). Only the conformances its
declaration and extensions name are listed; those inherited from an Objective-C superclass are
already on the superclass's C# type. The interface lets the object pass where the protocol is
expected, and Swift and Objective-C callers reach the Swift implementation. The interface's
required members are not forwarded, though: a managed call through the interface
(`((INSCopying)value).Copy(null)`) lands on the platform's default body, which throws
`You_Should_Not_Call_base_In_This_Method`. The class's own bound members still call Swift.

Two smaller shapes change with it. A Swift protocol requirement that returns a protocol declared in
Objective-C now reads the object back on a Swift conformer; it previously carried SB0003 and threw,
so the member keeps its signature and loses the obsolete marker. In a mixed binding whose
Objective-C half declares a class and a protocol of one spelling, with the class imported into
Swift under another name, the companion now names the protocol's interface `I{Name}Protocol`, as
Swift names the protocol `{Name}Protocol`. It previously followed the class's new name, so Swift
members typed by the protocol referenced an interface the companion never declared (unsafe-before).

### Parameter names changed since sdk-v0.20.2

c2cd4428 gives each overload of a specialized or default-omitting family its own parameter names;
before it, a member could borrow a sibling's names. Every rename below keeps the C# signature, so
positional callers compile unchanged and only named arguments break. Xcode 26.3, `sdk-v0.20.2`
against the candidate:

| Module | Renamed | Members (old → new) |
|---|---|---|
| RealityFoundation | 16 | `AnchorEntity(Vector3)` transform → position; `BoundingBox.Union`, `Contains`, `FormUnion(Vector3)` other/boundingBox → point; `ShaderGraphMaterial.CreateAsync(string, byte[])` url → data; `ShapeResource.GenerateConvex(MeshResource)`, `GenerateConvexAsync(MeshResource)` points → mesh; `MeshResource.Generate`/`GenerateAsync`/`CreateAsync` forms; `Entity.ChildCollection.Append` children → array/sequence; `Entity.ComponentSet.Set<T>` components → component; `Scene.AnchorCollection.Append` sequence → array; `CustomMaterial.CustomMaterialTexture(TextureResource)` texture → resource |
| AppIntents | 4 | `EnumURLRepresentation(string)` and two specialization factories urlRepresentations → value; `NegativeAppShortcutPhrase.StringInterpolation.AppendInterpolation(AppShortcutPhraseToken)` subject → token |
| MusicKit | 6 | `MusicPlayer.Queue.InsertAsync(Album \| Playlist \| RecentlyPlayedMusicItem \| Song \| Station \| Track, …)` entry → playableItem |
| VisionKit | 3 | `ImageAnalyzer.AnalyzeAsync(CGImage \| CIImage \| UIImage, …)` pixelBuffer → cgImage / ciImage / image |
| TipKit | 2 | `Tips.Rule(CompoundOperation, IEnumerable<Rule>)` parameter, parameterBuilder → operation, rules; `Tips.ActionBuilder.BuildExpression(Action)` component → element |
| RoomPlan | 1 | `CapturedRoom.ModelProvider.ModelFileURL(Object)` category → object |
| MusicKit | 4 | `MusicPlayer.Queue.InsertAsync(IEnumerable<Album \| Playlist \| Song \| Track>, …)` entry → items |
| CryptoKit | 91 | `Signature(…)` and `IsValidSignature(…, …)` on the P256, P384 and P521 signing keys, `Curve25519.Signing.PrivateKey`, the MLDSA65 and MLDSA87 private keys and their Secure Enclave forms (every specialization and the generic form): the message parameter data → `@for` |
| RealityFoundation | 3 | `EntityCollection.ReplaceAll(Entity.ChildCollection \| RealityRenderer.EntityCollection)`, `ReplaceAll<S>(S)` entities → value |

The last three rows come from keying overload facts by the type a typealias names. The interface
producer now records each overload's facts under the parameter types as written and as desugared,
and an overload with no entry of its own no longer reads the family's label-only entry (the last
declaration's) unless every overload of the family agrees with it; it takes only the names every
overload gives a position, and keeps its argument label (or a name derived from its type) where
they differ. The four sequence specializations of `insert(_ playableItems: S, …)` share their
written signature with `insert(_ entries: S, …)`, so neither entry can be told apart and they fall
back to a name derived from the parameter type instead of the `entry` of the single-entry overload.
CryptoKit's `signature(for digest: D) where D: Digest` and `signature(for data: D) where D:
DataProtocol` differ only in a where clause, so the message parameter takes its label, `for`;
`data` was the last declaration's name, which the `Digest` overloads used to borrow, while the
`signature` they all share is kept. The producer keys parameter names by the type's last name, so
the `EntityCollection` protocol's `replaceAll(_ entities:)` shares its family with
`RealityRenderer.EntityCollection.replaceAll(_ children:)`; the two disagree, and the protocol's
members no longer take `entities` from whichever came last. Xcode 27.2, iOS
simulator SDK, the branch base against the branch, across AppIntents, ActivityKit, CryptoKit,
FamilyControls, LiveCommunicationKit, MusicKit, ProximityReader, RealityFoundation, RoomPlan,
StoreKit, TipKit, Translation, VisionKit, WeatherKit and WorkoutKit.

No other shipped Apple framework package renames a parameter.

### Members a build that does not route would refuse

The candidate's direct Swift-convention imports that routing replaces (RealityFoundation 23,
RealityKit 1, MusicKit 1, AppIntents 21) made the same call with no guard at `sdk-v0.20.2`:
unsafe-before. Routed, they reach Swift through a bridge on every engine. A binding built without
routing (`SwiftRouteBridges=false`, or no lowering receipt collected) keeps those imports guarded,
and 15 RealityFoundation members and `MultipeerConnectivityService.Owner` (RealityKit), whose shapes
include `SelfRegister`, then throw on Mono. The package pipeline must route. Routing cannot reach a
member whose plan is refused as `NotPublicFromInterface` (packaging-blocker cause 3 below): such a
member stays guarded in every build, and where its shapes include `SelfRegister` it throws on Mono
for good. The release checkpoint met this in one third-party library family: 159 guarded
transitions refused this way, most of the 165 members that family loses on Mono (its defects
table).

### Packaging blockers: bindings the SDK generates that its own checks refuse

A dry build of the downstream package set (the Apple framework packages and ten third-party
libraries, .NET 10 + Xcode 26.3, iOS and tvOS simulator, build only) against this branch's packages,
before the fixes recorded under Dispositions, built and packed every library, but nine test apps
failed to build and one sibling package failed to pack. In every case the binding carried a valid
transition manifest that the same SDK wrote, and the pack-time check (`SWIFTBIND133`) or the
consumer check (`SWIFTBIND132`) refused it. At
`sdk-v0.20.2` no such check existed and all of them built, so each is a whole-package regression
for its consumers on every Mono app and every .NET 11 app that is not NativeAOT. There are three
causes.

**1. Swift-convention reverse callbacks (R4).** When a member with a closure parameter, or a
closure-typed property setter, cannot take the `@_cdecl` closure wrapper
(`ClosureEmitter.CanConvertToCdecl` declines it: a constructor, a mutating or generic member, a
member of a generic type, a protocol-existential argument, …), the generator keeps a direct
Swift-convention call and hands Swift the closure as an
`[UnmanagedCallersOnly(CallConvs = [CallConvSwift])]` callback. It guards the member with shape
`ReverseCallback`, which `SwiftTransitionGuard` refuses only on the CoreCLR interpreter x64. The
transition rules treated every Swift-convention `UnmanagedCallersOnly` method as an R4 violation
whether or not a guard covered it, and both checks refused an assembly with any R4 violation.

- `SwiftBindings.Apple.RealityFoundation` does not pack: `Entity.PlayAudio(AudioGeneratorConfiguration, Func<…>)`,
  `PrepareAudio(…)` and their two new overloads, 4 callbacks. RealityKit's app fails through it.
- Five of the ten third-party libraries fail the consumer check for the same reason (2 to 24
  callbacks each), on closure parameters of methods and on closure-typed property setters of
  nested configuration structs.

The BindingTests corpus had no member of this shape (its compile-check assembly scanned R4 = 0),
so neither the compile gate nor the transition gate met it.

**2. Lowering predicted differently from what swiftc compiles (one library).** The SDK routed two
members through bridges whose plans disagree with the collected lowering receipt: an initializer
whose swiftc lowering is `swiftcc ptr (ptr noalias, ptr noalias, ptr, i64, ptr, i64, ptr, ptr swiftself)`,
and a getter the plan lowers through an indirect (sret) result while swiftc returns `ptr`. The
consumer check refuses each as "planned through `SBSR_…`, but its lowering evidence does not make it
executable".

**3. Evidence collection cannot name some types (one library, four modules).** The receipt
collector's probe fails on types the module surfaces under another name or through Objective-C
(`no type named '…' in module '…'`, `swiftc shows no $s…`), yet the plans still route those members:
42, 89, 61 and 9 refused checks across the four modules.

#### Dispositions

| Cause | Disposition | Commits |
|---|---|---|
| 1. Swift-convention reverse callbacks (R4) | **Guarded acceptance**, one check for the transition gate, SWIFTBIND133 and SWIFTBIND132 (all three run `ResidualGuardCheck.AcceptedReverseCallbacks`). A private Swift-convention callback whose address stays in a private static field and reaches Swift only through members guarded for every shape of its signature passes R4. A public, exported, escaping, unguarded or under-guarded callback, or one whose signature carries `SwiftSelf<T>`, still fails R4 in all three. **Root fixes** for values that crossed wrongly: result completions with metadata-backed payloads take the `@_cdecl` adapter; Swift-lane address-only results are written through the indirect-result register; `Optional` value-wrapper arguments and results go through `Optional<T>`; class results return at +1; results Swift explodes across return registers are refused at generation. **Engine refusals:** `ReverseCallback` on the CoreCLR interpreter x64. A callback that takes both an error and an indirect result also carries `SpecialBeforeArguments`, which CoreCLR without a JIT refuses on arm64: the interpreter, and ReadyToRun iOS and tvOS apps, which share its mask. | `bdd363fe`, `bced45db`, `9ac60e18`, `b5ebaa13`, `5bd79fcb` |
| 2. Lowering predicted differently from swiftc | **Predictor fixed**: a class-bound generic value, and its Optional, is passed and returned as one reference, including Apple protocols that are class-bound only through their own refinement. A plan the receipt contradicts stays fatal rather than falling back: the guarded direct import would make the same wrong call. | `0b43aed1` |
| 3. Evidence collection cannot name some types | A forward plan to a target the public module interface cannot name (internal, `@usableFromInline`, SPI) is refused as `NotPublicFromInterface` and stays a guarded direct import, instead of an evidence gap that refuses the package. | `28a9b4bf` |

Downstream dry build (.NET 10 + Xcode 26.3, iOS and tvOS simulator, build only, local feed of this
branch's packages):

| | Library builds | App builds | Sibling packs |
|---|---|---|---|
| Before | all pass | 9 fail SWIFTBIND132 | RealityFoundation fails SWIFTBIND133 |
| After | 27 / 27 | 32 / 32 (26 iOS, 6 tvOS) | 2 / 2 |

The packaging blockers are closed. Each cause has a first-party BindingTests fixture or unit
fixture of its shape; the downstream patches and logs are outside this repository.

## Behaviour changes

Signatures unchanged; what a call does at run time differs from `sdk-v0.20.2`.

| Member | Change | Engines affected | Disposition |
|---|---|---|---|
| Every generated member that projects a Swift `async` function and takes a `CancellationToken` (methods, async getters, parent-only async specializations, cross-module async extensions). The `Task` overloads generated for Swift completion-handler methods have their own row below. | At `sdk-v0.20.2` the token's callback cancelled the Swift task and set the returned `Task` to `Canceled` at once, so a value the Swift function committed after the request (a purchase, a write) was dropped and the caller was told nothing happened. The token now only requests cancellation of the Swift task, and the `Task` settles from the Swift function's own outcome: `CancellationError` gives `Canceled` with the caller's token, a returned value completes it, any other error faults it. A token that is already cancelled at the call still returns a `Canceled` task without calling Swift, and a call with no token, or whose token never fires, behaves as before. A caller who wants to stop waiting regardless uses `task.WaitAsync(token)`; each such member's XML documentation now says so. A Swift function that never checks for cancellation now runs to completion before its `Task` settles. | all | behaviour change |
| Every `…Async(…, CancellationToken)` overload the generator adds for a Swift method that reports through a trailing `@escaping` completion handler and returns nothing (shapes `() -> Void`, `(T) -> Void`, and the error shapes `(Error?) -> Void`, `(T?, Error?) -> Void`, `(Result<T, Error>) -> Void`, which are new in this release: see "Task overloads for completion handlers that report an error"). | At `sdk-v0.20.2`, where only the first two shapes had such an overload, the token's callback set the returned `Task` to `Canceled` at once, although such a method returns nothing that could cancel it and the Swift operation ran on: a value its completion handler delivered afterwards was dropped (a class result left to the finalizer) and the caller was told nothing happened. The token is now checked only before the call: a token that is already cancelled returns a `Canceled` task without calling Swift. Once the method has been called the token has no effect, and the `Task` settles from the completion handler: a value completes it, an error faults it with the exception a synchronous `throws` member raises for that error, as it did without a token. A completion handler that is never called leaves the `Task` pending whether or not the token fires, as an untokened call always did; a caller who wants to stop waiting regardless uses `task.WaitAsync(token)`, and each overload's XML documentation now says so. Completion-handler methods that return a cancellable handle get no `Task` overload (unchanged), so none of these overloads can forward a cancellation request to Swift. | all | behaviour change |
| Every member that returns, or hands to a callback, a value of a protocol with an `init` or `static` requirement (a protocol a C# class cannot witness for Swift). | Such protocols used to get no proxy at all, so reading a Swift-made value through the C# interface threw `NotSupportedException`. They now get a forward-only proxy: methods and getters on a value Swift hands out call Swift. Setters, subscripts and `Consume` on that value still throw `NotSupportedException` (SB0003). Members that would pass a C#-implemented object to Swift as that protocol still cannot, and carry the SB0008 warning; the marker now covers every such member, including ones reached only through a forward-only proxy. | all | behaviour change |
| Every `I{Protocol}` member that projects an `async` Swift protocol requirement, implemented by a C# class and called from Swift | At `sdk-v0.20.2` Swift suspended on the C# implementation only when the requirement returned a blittable primitive and took at most four arguments; every other shape blocked the calling Swift thread until the implementation's `Task` completed (a deadlock when the implementation needed that thread, the main actor's included), and an exception from it ended the process. The implementation also always received `CancellationToken.None`, and an `OperationCanceledException` reached Swift as an ordinary error. Now every requirement suspends except one with a typed error clause, an `inout` parameter or a non-copyable parameter, which keeps the blocking call and says so in its `SB0003` message and an `AsyncRequirementCalledSynchronously` report row. An exception reaches Swift as an error carrying its message, an `OperationCanceledException` as `CancellationError`, and cancelling the Swift task cancels the token a throwing requirement's implementation receives. A non-throwing requirement has no way to report cancellation and still receives `CancellationToken.None`, and so does a throwing requirement that shares its Swift witness with a non-throwing requirement of the same name and signature in another protocol of the module. Cancellation only requests: the call settles from the implementation's own outcome. An exception from the implementation of a requirement declared without `throws`, or reached through such a shared witness, still ends the process, with a message naming the requirement. | all | behaviour change |
| Every C# property that projects a `@MainActor` Swift property (a member of a `@MainActor` type or one that carries the attribute, less a `nonisolated` or `nonisolated(unsafe)` one; subscripts are unchanged) | At `sdk-v0.20.2` such a property's getter and setter called Swift on the caller's thread without a check, although the property's methods already carried the Debug main-thread guard. In a binding built in Debug, the accessors now carry the same guard: an access off the main thread throws `InvalidOperationException` naming the member, as a call to one of its methods does. A Release build is unchanged. A caller marshals the access onto the main thread, as Swift requires. | all (Debug builds) | behaviour change |
| Every member that returns `any Encodable` or `any Decodable`, or an optional of either, in any position (function or method result, protocol requirement result on a proxy or a C# implementation) | The result was an `object` holding the existential, which could not be passed back to Swift. It is now the runtime carrier, typed `ISwiftEncodable` or `ISwiftDecodable`: it passes back to any member taking the same existential, and Swift encodes or decodes it with the vended type's own witnesses. A C# implementation of `ISwiftEncodable` or `ISwiftDecodable` passed to Swift throws `NotSupportedException` before the call, as it did before through the C# interface. | all | behaviour change |
| Every `I{Protocol}` of a Swift protocol that refines `Encodable`, `Decodable` or `Codable` | Each requirement of the proxy used to refuse on its own, and a stub `encode(to:)`/`init(from:)` was emitted for the module's EveryProtocol conformance. The proxy is now forward-only and read-only: a Swift-vended value reads through its own witnesses, and a C# implementation passed to Swift is refused (SB0008), since it could not encode or decode itself. | all | behaviour change |
| A subclass method with an inherited method's Swift name and parameter types under other argument labels (`scale(times:)` beside an inherited `scale(by:)`) | It used to emit under the inherited C# name with `new`, hiding the inherited method, and with it the protocol witness the base class provides, from C# callers of the subclass. It is now named by its labels (`ScaleTimes`), or by its parameter types when that name is taken, and recorded in the binding report's `OverloadRenames`. Overrides of it adopt the new name at every depth. A member whose Swift name differs only by case keeps the earlier hiding. | all | intended |
| Every conformance of a generic Swift type to `Equatable`, `Encodable` or `Decodable`, or to a protocol refining one, when the module ships a swiftinterface | The interface (`IEquatable<T>`, `ISwiftEncodable`, `ISwiftDecodable`, or the refiner's) used to be declared only when a generic parameter's constraint proved the conformance. The swiftinterface's own clause now decides: a conformance declared without a `where` clause is declared on the open generic type, and one declared only with a `where` clause stays undeclared, with a report row quoting the clause. A clause that names the protocol through a type alias (`typealias Storable = Codable`, `struct Box<T>: Storable`) counts as naming it. A module without a swiftinterface keeps the earlier rule. | all | behaviour change |
| Every generated member that hands Swift a value of an enum with cases that crosses by case identity (projected as a C# enum: every non-`@objc` Swift enum, raw-valued ones included), as the receiver of an extension member, a parameter or an element of a collection argument. | A C# enum value is a bare integer, so `default`, a cast or a deserializer can produce one that names no Swift case. At `sdk-v0.20.2` such a value reached Swift, whose case switch ended the process (`... names no case of ...`). It is now checked before the call: the member throws `ArgumentOutOfRangeException` naming the enum and the value, and Swift is not called. The check needs no reflection (it stores the value through the enum's case codec), so it runs on NativeAOT; an enum whose Swift metadata does not resolve passes unchecked, and the Swift trap stays the backstop. A C# callback that returns such a value to Swift still ends the process, as the exception cannot cross back into Swift. An `@objc` enum, which crosses as its raw value, is unchanged. One family of sites did not trap before: a SwiftUI view session's `Create` and property updates rebuilt a raw-valued enum with `init(rawValue:)` and threw `InvalidOperationException` when no session came back; they now throw the same `ArgumentOutOfRangeException` before the bridge, so a caller catching `InvalidOperationException` there must catch `ArgumentOutOfRangeException` (an `ArgumentException`) instead. Elsewhere there is no old behaviour to opt back into: the old outcome was the end of the process. | all | behaviour change |
| Every generated member that hands Swift a value of an `@objc` enum with an integer raw value (which crosses as that raw value), as the receiver of an extension member, a parameter or a C# callback's result. | A value that is the raw value of no case (`default`, a cast) reached Swift, whose `init(rawValue:)` had nothing to return: a parameter ended the process in the wrapper's `preconditionFailure`, a callback's result in a force unwrap. A value that is not a declared case (or any value, for an enum whose constants are not its raw values because one does not fit a 64-bit integer) is now checked before the call: the binding asks Swift whether it names a case (an `@objc` enum may have cases the interface does not show) and, when it does not, throws `ArgumentOutOfRangeException` naming the enum and the value, and Swift is not called. In a callback to a throwing Swift closure the exception reaches Swift as an error; in a non-throwing closure, which has no error channel, the process ends through `Environment.FailFast` with a message naming the enum and the value, as a callback result naming no case of a case-identity enum already did. The check applies to the `@objc` enums of every Swift module the generator binds. | all | behaviour change |
| Every member a protocol proxy inherits from a parent protocol (a method, property getter or setter, or async method of `IParent` called on a Swift-vended value typed as `IChild : IParent`) | The child's proxy implemented each inherited member with a stub that threw `NotSupportedException` ("dispatch via parent protocol proxy") and carried an `[Obsolete]` hiding it, so a value Swift returned as the child could not answer the parent's members from C#. Each now forwards through the parent's proxy over the same value, whose witness table the child's existential carries: methods, getters and setters call Swift, and a setter or `mutating` method's change is copied back into the value. Two parents whose distinct requirements project to one C# signature (`pick(left:)`, `pick(right:)` as `Pick(int)`, whether or not they return the same type) each reach their own requirement through their own interface; the child's own member that shares such a signature no longer answers the parent's slot. An async inherited member forwards too, and like the parent proxy's own (SB0003) it reaches only a C# implementation. A parent whose proxy is suppressed, Objective-C based or has associated types keeps the stub. | all | behaviour change |
| Every `mutating` protocol requirement called through a protocol proxy on a Swift-vended value (`IP.Bump(...)` for `mutating func bump(_:)` on `any P`) | The witness accessor ran the requirement on its own copy of the value and dropped it, so the call returned normally and the value kept its old state. The accessor now stores the mutated value back into the proxy's container on every exit, including a throw, as the property setters already did. | all | behaviour change |
| A subclass of a generated protocol proxy passed where a parent protocol is expected | The runtime looked the proxy up by its exact type, missed the subclass, and passed its container unchanged, with the child protocol's witness table where the parent's belongs. The lookup now walks the subclass's base types, so it is retargeted like the proxy it derives from. | all | behaviour change |
| Every property setter and `mutating` method of a protocol proxy called on a value Swift lends rather than hands over (a closure's `any P` argument, the `any P` argument of a C# conformer's witness) | Such a proxy wraps the caller's bytes without a reference of its own. A setter changed the caller's boxed value in place, and a store-back released the box the caller still held. The proxy now takes its own copy before the first mutation, so the change lands on that copy and the caller's value is untouched. A proxy over a value Swift handed over (a return value) already owned it and is unchanged. | all | behaviour change |
| Every member of a protocol composition proxy (`I{A}And{B}` for a Swift-vended `any A & B`: the methods, property getters and setters, `mutating` methods and async methods of each composed protocol and of the protocols they inherit) | Each member was a stub that threw `NotSupportedException` ("Cannot access member on Swift-backed composition existential") and carried an `[Obsolete]`. Each now runs on the composed protocol's own proxy over the same value, with that protocol's witness table looked up from the value's dynamic type. A setter or `mutating` method runs on a copy that is copied back, so Swift reads the change when the value comes back; the composition still releases its value once. An async member forwards and, like the composed protocol's own proxy (SB0003), reaches only a C# implementation. A composed protocol whose proxy is suppressed, Objective-C based or has associated types keeps its stubs. | all | behaviour change |
| A child protocol proxy's member that a parent declares with the same name, labels and parameters and a return type the child's own return cannot be cast to: two independent parents (`reading(at:) -> Int32` and `reading(at:) -> String`), or a refinement that returns an unrelated class | The parent's interface slot that the public member does not answer threw `NotSupportedException` (its return is not assignable to the other's). It now reaches that parent's own witness through that parent's proxy. A refinement whose return is a subclass of the parent's keeps its cast forwarder; two independent parents (or composed protocols) whose returns up-cast no longer answer the second one's slot by casting the first one's result, since a conformer may implement the two witnesses apart. The stub, and its `CovariantReturnNotRepresentable` report row, remain only for a parent with no proxy, and the row now says so; such a parent's slot is now a stub too when the cast would have run an independent protocol's witness. | all | behaviour change |
| The Dispose of a generated SwiftUI bridge session (`{View}Session`, simple and async views) | A Dispose re-entered from the session's own unbind (a view model's `PropertyChanged` remove accessor that disposes the session) unbound it a second time, and two threads, or a Dispose and the finalizer, could both free it. The first Dispose now claims the release atomically before it unbinds, and every later one returns at once; the session is freed even when the unbind throws. | all | behaviour change |
| Inherited and composed members of a protocol proxy called inside a `SwiftDisposeScope` | Each call made a short-lived proxy over the value that the scope kept until it exited: no Swift reference was held, but the scope grew by one object per call. The proxy now leaves the scope as soon as it is made. | all | behaviour change |
| `SwiftEscapingClosure.Dispose()` (a Swift closure wrapped by `SwiftClosureFactory.WrapSwiftClosure`, or one the binding holds for a returned closure) | Dispose released the closure's context before marking itself disposed, so a Dispose re-entered while Swift tore the context down, a second thread's Dispose, or Dispose racing the finalizer released the context a second time (an over-release that ends the process). The first Dispose or the finalizer now claims the release atomically before any release, and every later one returns at once. | all | behaviour change |
| `KvoToken.Dispose()` (the token a generated KVO observe method returns) | Two Disposes on different threads could both invalidate the observation (an over-release of the `NSKeyValueObservation`), and the second could free the change handler while the first was still invalidating. The first Dispose now claims the token atomically; the handler stays rooted until its invalidation returns and is freed even when the invalidation throws, which is not retried. | all | behaviour change |
| `SwiftOptional<T>.Dispose()` and `DisposeAfterConsumption()`, `SwiftAsyncStream<T>.Dispose()`, `SwiftDisposeScope.Dispose()` | Each checked a disposed flag and then set it, so two calls on different threads could both run the release: a `SwiftOptional<T>`'s `Dispose` on one thread and its `DisposeAfterConsumption` on another freed its buffer twice. Each now claims the release with one atomic exchange, so exactly one call releases, whichever runs first; a caller that consumed the value in Swift must still make `DisposeAfterConsumption` the first call. Generated code makes its own optional for each call, which no other thread can reach. | all | behaviour change |

## Totals

| Surface | Rows (removed, reshaped, skipped or guarded at any point on the branch) | unsafe-before | refused-pre-native | withdrawn | intended | regression fixed | regression open |
|---|---|---|---|---|---|---|---|
| BindingTests corpus | 13 | 10 | 2 | 0 | 1 | 0 | 0 |
| SwiftBindings.Runtime | 0 | | | | | | |
| SwiftBindings.Apple | 0 | | | | | | |
| RealityFoundation | 58 | 49 | 2 | 0 | 2 | 5 | 0 |
| RealityKit | 7 | 7 | 0 | 0 | 0 | 0 | 0 |
| MusicKit | 6 | 0 | 0 | 0 | 1 | 5 | 0 |
| AppIntents | 11 | 2 | 8 | 0 | 1 | 0 | 0 |
| ProximityReader | 1 | 1 | 0 | 0 | 0 | 0 | 0 |
| TipKit | 8 | 4 | 0 | 0 | 1 | 0 | 3 |
| Other shipped Apple framework packages (ActivityKit, CryptoKit, FamilyControls, LiveCommunicationKit, Matter, MatterSupport, RoomPlan, StoreKit2, Translation, VisionKit, WeatherKit, WorkoutKit) | 0 | | | | | | |
| **All** | **104** | **73** | **12** | **0** | **6** | **10** | **3** |

The 10 fixed rows are public again; 94 members remain removed, reshaped or guarded, three of them
an open regression (the TipKit specializations). The three packaging causes above are closed: every
downstream library packs and every test app builds. Parameter renames are counted in their own
table above, not here.

## Candidate changes since the first measurement

The candidate (`4600d8f2`) adds `defect-closure-3`, the packaging-blocker fixes and four
generation batches to the tree the sections above first measured. Against that measurement the API
manifest gains 177 members and loses none, and the skip surface moves by 24 markers, each from a
fixture added after it:

| Change | Markers | Source |
|---|---|---|
| `Existential type fallback` (`UnsupportedSwiftType`) | 21 → 35 | `Lifetime/NoProxyExistentialReturns.swift` (`500f011b`): members of the new fixture whose existential has no proxy. They are fixture members, never public before. |
| `SB0001` "a closure parameter shape the C wrapper bridge cannot marshal" | 1 → 0 | `500f011b`: the member now takes the closure wrapper. |
| `Unsupported`: generic constructors with method-own type parameters | +3 | `PinnedUrlOrSequenceSession.init` (`b1c56c11`), `FlooredAdopter.init`, `FlooredHost.init` (`15a4b4fe`) |
| `Unsupported`: constrained-extension properties on a single specialization | +8 | `PinBox.Op.Options.first`, `.second` (2 each), `.rawValue`, `PinBox.Op.label`, `PinBox.Op.tag`, `PinBox.Unit.rawValue` (`15a4b4fe`, `Generics/ConstrainedExtensionNestedTypes.swift`) |

No member present at `sdk-v0.20.2` gained a marker. The reverse-callback disposition (cause 1) is
delivered as recorded under Dispositions: the packed SDK's `SwiftBindings.Tasks.dll` carries
`ResidualGuardCheck.AcceptedReverseCallbacks`, and the release checkpoint below exercised it.

### Specializations named apart, and manifest lanes now listed

Concrete specializations whose Swift siblings project to one C# name are now named by the overload
resolver instead of colliding, specializations key their claims on the Swift member instead of its
C# spelling, and module conformances of `Int` and `Double` are specialized. The API manifest gains
2116 entries and loses none: the manifest now lists what these lanes always emitted.

| Change | Disposition | Members |
|---|---|---|
| Async siblings of a method-generic or generic-parent specialization (`load(_:)` beside `load(from:)`, `fetch(_:)` beside `fetchAsync(_:)`) were refused as duplicate signatures, or two of four were dropped silently. They are named apart by their Swift labels with no numeric suffix (`LoadFromAsync`, `FetchAsyncWithKAsync`, `DescribeFromWithStringAsync`, `DescribeAsyncAsync`); the first-declared sibling keeps the bare name, so no member that was emitted before changes its name. | intended (additive) | fixture `Generics/CsmAsyncSiblingNames.swift` |
| Two types declaring the same async specialization shared one claim key, so the second type's member was refused. The key names the declaring type. | regression, fixed | `CsmAsyncSiblingMirror.LoadAsync` |
| Route C key-path sort siblings (`sort(by:ascending:)`, `sort(using:ascending:)`, `sort(by:descending:)`) shared one claim, so the second was dropped silently and the third declared a second `Sort` with the first's signature (CS0111). They are named apart (`SortUsingAscending`, `SortByDescending`); a sibling the resolver refuses is now reported as a duplicate signature instead of dropped. The trampoline also passes a keyword-escaped label (`using`) through as Swift spells it. | regression, fixed | fixture `KeyPath/KeyPathRouteCSiblings.swift` |
| The key-path init factory deduplicated value overloads by their C# type, so Swift `String` and `String?` collapsed onto one `string` overload and the second either replaced the first or failed with CS0111. The overload is claimed by its Swift value type: when two Swift types close to one C# overload, neither is emitted and each is reported (`DuplicateSignature`). An Apple typed enum projects to a value type, so it and its optional remain two overloads. | regression, fixed | cross-module key-path factories only |
| A module's conformances of `Int` and `Double` to its own protocols were not specialized; they are, as `Measure(nint)` and `Measure(double)` beside the module's own conformers. A conformance of `String` is not specialized: the parser drops a foreign non-trivial standard-library struct's conformances before the specializer sees them. | intended (additive) | fixture `Generics/CsmStdlibConformers.swift` |
| API-manifest lanes now listed: native-width forwarders, protocol interface members (keyed on the requirement's symbol), SwiftUI bridge session members, `Dispose()` included (read from the bridge's own C# file), key-path bag accessors and concrete specializations. Case-by-index accessors are not yet listed. | listed, no surface change | 2116 entries: SwiftUI sessions 858, interfaces 701, forwarders and other members 469, key paths 52, specializations 36 |

### Specializations named by the shared method-name rule

The concrete-specialization emitters (synchronous, asynchronous, and asynchronous on a generic
parent) named methods with plain PascalCase. They now take the shared method-name rule their
open generic methods take, as the constrained-extension emitter does since the change above: a
zero-argument noun that returns a value takes `Get`; a name a sibling property holds takes the
collision rename (`…Method`); `dispose` and `finalize` become `DisposeSwift` and `FinalizeSwift`;
`Async` is dropped before it is added. Where the name a shipped binding declared changes, the
former spelling stays as an `[Obsolete]`, `[EditorBrowsable(Never)]` forwarder. A specialization
keeps its former name instead when another member already declares the shared name with the same
parameters (a non-generic `dispose(with:)` owns `DisposeSwift(Key)`), and it gets no forwarder when
another member of an overlapping arity already declares the former one. Measured by generating the
BindingTests corpus with the base generator and with this change from one input: the API manifest
gains 328 entries and loses none that shipped (six new-fixture signatures are respelled with the
bare conformer name their hints give, under the same entry symbols), and the skip surface loses
three markers, each on a new fixture's async specialization that now binds. The skip-surface
baseline gains one marker, the open generic `CsmDisposeOverloads.dispose`, which a protocol with
associated types keeps from binding open; its specializations are the fixture's surface.

| Member | Change | Engines affected | Disposition |
|---|---|---|---|
| `UIKitTransitionBox` specializations `Font`, `Path` (56 each, one per conformer extension class) | Became `GetFont`, `GetPath` | none | additive-with-obsolete |
| `BufferModeDescribablePair` `CombinedDescription` (16); `DescribableHolder` `Held` (4); `KeyVaultBox`, `DefaultedCursor` `Describe` (4, 2); `GenericContainer` `Count`, `TagBytes` (3 each); `TypedBag` `Count`; `KeyedBag`, `TaggedBag` `Length`; `NcPort` `Peek`; `AsyncRefBag` `PayloadTag`; `RefinableBag` `RefinedLabel`; `PinRange` `CoarseUnitsTwice`, `FinePerCoarseTwice`; `RefWeighedBox` `PlainUnits`, `LabelledUnitsAsync` | Became `Get…` (`GetCombinedDescription`, `GetHeld`, `GetDescribe`, `GetCount`, `GetTagBytes`, `GetLength`, `GetPeek`, `GetPayloadTag`, `GetRefinedLabel`, `GetCoarseUnitsTwice`, `GetFinePerCoarseTwice`, `GetPlainUnits`, `GetLabelledUnitsAsync`) | none | additive-with-obsolete |
| `MacAuthenticator` specializations `Finalize` (2) | Became `FinalizeSwift` | none | additive-with-obsolete |
| `CsmAsyncSiblingBox` `DescribeAsyncAsync` (2) | Became `DescribeAsyncWithStringAsync`: the shared rule drops `Async` before adding it, so `describeAsync(_:)` closes onto its sibling's name and is named by its parameter | none | additive-with-obsolete |
| `CsmAsyncPropertyNameStore.LoadFromMethodAsync(CsmAsyncBetaKey)` | new fixture member: an async specialization beside a property of its name steps around it as the ordinary method does (MOP-D C12; the report row is gone) | none | intended (addition) |
| `Measure`, `Describe`, `Echo` over `bool` and `string` on `CsmStdlibMeter`; `PinnedCellReader.ReadNint`, `ReadDouble`, `ReadString` | A module's conformance of `Bool`, and of `String` (a foreign non-trivial standard-library struct, whose conformances the parser dropped), now specializes; `echo(_:)` brings a scalar generic result back as itself (MOP-D C8, C9) | none | intended (addition) |
| `CsmCrossConstraintStore` `Pick`, `PickFrom`, `LoadAsync`, `LoadFromAsync` | new fixture: siblings constrained to different protocols close to one signature over a key conforming to both, and the later one is named by its labels (MOP-D C3; the report row is gone) | none | intended (addition) |
| A case-only sibling pair (`run` beside `Run`) | unchanged: the pair has no label or parameter type to name it by, and the overload-name gate forbids a numeric suffix, so the later member keeps its `DuplicateSignature` report row (MOP-D C4) | none | intended (row kept) |
| `CsmDisposeOverloads`, `CsmDisposeBesideConcrete`, `CsmLaneSiblings`, `CsmAsyncFormerNameStore` | new fixture `Generics/CsmNameOwnership.swift` (`CsmNameOwnershipTests`): which member owns a former or a shared name | none | intended (addition) |
| Case-by-index accessors of simple enums (83, for example `LogLevel.Critical`) | listed in the API manifest | none | listed, no surface change |
| Members of constrained extensions bound as `…Extensions` classes (43) | listed in the API manifest | none | listed, no surface change |
| Apple frameworks (the 15 the validation corpus binds, with their Mac Catalyst, macOS and tvOS runs), generated with the base generator and with this change from one input | `HMAC` specializations `Finalize` (8 per platform) became `FinalizeSwift`, and `MusicLibraryRequest` specializations `ResponseAsync` (7) became `GetResponseAsync`, each with its forwarder; 8 empty `…boolCsmExtensions` classes appear in AppIntents and RealityFoundation beside the existing empty `…nintCsmExtensions` and `…doubleCsmExtensions` ones; no other C# changes. The iOS manifests gain 186 entries and lose none: the 15 renamed members, 34 constrained-extension getters (StoreKit, RealityFoundation, WeatherKit) and 137 case-by-index accessors. RealityFoundation fails its compile with the same recovery non-convergence with and without this change. | none | additive-with-obsolete |
| `From{Conformer}` factories of a generic initializer constrained to `Equatable` | unchanged: one factory per conformer the specializer knows, routed through the `@_cdecl` wrapper beside the direct initializer. The count grows linearly with the conformers, which is the surface a specialization promises. | none | intended (kept) |

## Release checkpoint on the candidate

The second checkpoint packed one package set from `5ab97b23` on the `net10-xcode26` profile
(`nuke pack --version 0.21.0-ck.2 --apple-version 26.2.10-ck.2`) and consumed it unchanged on all
three supported pairings. It supersedes the first checkpoint (`4600d8f2`, `0.21.0-ck.1`), whose
results are in this file's history. ApiCompat against `SwiftBindings.Runtime 0.20.2` passed, and so
did the transition evidence: the Runtime is `PresentValid` on its five frameworks (4 bridges, 4
twins, 28 imports) and the Apple supplement on two manifests (20 imports). The packed
residual-guard check found no hazardous import.

| Package | sha256 |
|---|---|
| `SwiftBindings.Runtime 0.21.0-ck.2` | `c22753bdafd258a4744345950145bd247cf6908f36e5c9862ddbb7744bebddf0` |
| `SwiftBindings.Sdk 0.21.0-ck.2` | `25f29329f47b9c3b4cb03470cca2c4f8843babebcb5fadab89ca93691315d5c0` |
| `SwiftBindings.Templates 0.21.0-ck.2` | `33b7a7fb8d5f3bc9d7fce67a261a266fe3db8241382dd6af7e2a252cffca5c60` |
| `SwiftBindings.Apple 26.2.10-ck.2` | `7f161b4efef9225e186621a5bbd82d06621b9b0ac06407949b0105c4eaa0ffe8` |

### Consumption on the three pairings

Each pairing restored from an empty private package cache and its own copy of the feed, in its own
copy of the downstream checkout with no `bin/` or `obj/`, and built every package (its library,
then its test apps). Every resolved `SwiftBindings.Runtime` and `SwiftBindings.Apple` in every
pairing's cache hashes to the packed nupkg above. Test apps ran on the iOS and tvOS simulators:
.NET 10 apps are Debug on Mono; .NET 11 apps run twice, Debug and Release. A .NET 11 Debug app runs
its own assembly and every binding it builds on the CoreCLR interpreter (the ReadyToRun composite
holds the framework and package assemblies only); Release adds the app to the composite.

| Package | Library: 26.3 / 27.2 / net11 | `net10-xcode26` | `net10-xcode27` | `net11-xcode27` Debug | `net11-xcode27` Release |
|---|---|---|---|---|---|
| Matter | pass / pass / pass | iOS pass 19/0/1 | iOS pass 19/0/1 | iOS pass 19/0/1 | iOS pass 19/0/1 |
| RealityFoundation | pass / pass / pass | iOS pass 42/0/3 | iOS pass 42/0/3 | iOS pass 42/0/3 | iOS pass 42/0/3 |
| MusicKit | pass / pass / pass | iOS pass 45/0/1, tvOS pass 44/0/2 | iOS pass 45/0/1, tvOS pass 44/0/2 | iOS crash, tvOS crash | iOS crash, tvOS crash |
| Translation | pass / pass / pass | iOS pass 15/0/1 | iOS pass 15/0/1 | iOS pass 15/0/1 | iOS pass 15/0/1 |
| LiveCommunicationKit | pass / pass / pass | iOS pass 23/0/1 | iOS pass 23/0/1 | iOS pass 23/0/1 (second run; the first timed out with no failure) | iOS pass 23/0/1 |
| RealityKit | pass / pass / pass | iOS pass 20/0/0 | iOS pass 20/0/0 | iOS pass 20/0/0 | iOS pass 20/0/0 |
| AppIntents | pass / pass / pass | — | — | — | — |
| MusicUnderstanding | — / pass / pass | — | iOS pass 39/0/0 | iOS pass 39/0/0 | iOS pass 39/0/0 |
| ActivityKit | pass / pass / pass | iOS pass 27/0/0 | iOS pass 24/0/3 | iOS pass 27/0/0 | iOS pass 27/0/0 |
| CryptoKit | pass / pass / pass | iOS pass 50/0/1, tvOS pass 50/0/1 | iOS pass 50/0/1, tvOS not run (the simulator install timed out twice, 240 s each) | iOS pass 50/0/1, tvOS pass 50/0/1 | iOS pass 50/0/1, tvOS pass 50/0/1 |
| FamilyControls | pass / pass / pass | iOS pass 16/0/0 | iOS pass 16/0/0 | iOS pass 16/0/0 | iOS pass 16/0/0 |
| MatterSupport | pass / pass / pass | iOS pass 10/0/1 | iOS pass 10/0/1 | iOS pass 10/0/1 | iOS pass 10/0/1 |
| ProximityReader | pass / pass / pass | iOS pass 11/0/0 | iOS pass 11/0/0 | iOS pass 11/0/0 | iOS pass 11/0/0 |
| RoomPlan | pass / pass / pass | iOS pass 34/0/2 | iOS pass 34/0/2 | iOS pass 34/0/2 | iOS pass 34/0/2 |
| StoreKit2 | pass / pass / pass | iOS unqualified 44/0/0, tvOS unqualified 39/0/0 | iOS unqualified 44/0/0, tvOS unqualified 39/0/0 | iOS unqualified 44/0/0, tvOS unqualified 39/0/0 | iOS unqualified 44/0/0, tvOS unqualified 39/0/0 |
| TipKit | pass / pass / pass | iOS pass 21/0/1, tvOS pass 21/0/1 | iOS pass 21/0/1, tvOS pass 21/0/1 | iOS pass 21/0/1, tvOS pass 21/0/1 | iOS pass 21/0/1, tvOS pass 21/0/1 |
| VisionKit | pass / pass / pass | iOS pass 42/0/0 | iOS pass 42/0/0 | iOS fail 40/1/1, then pass 42/0/0 on a second run | iOS fail 40/1/1 (not run again) |
| WeatherKit | pass / pass / pass | iOS pass 27/0/1, tvOS pass 27/0/1 | iOS pass 27/0/1, tvOS pass 27/0/1 | iOS pass 27/0/1, tvOS pass 27/0/1 | iOS pass 27/0/1, tvOS pass 27/0/1 |
| WorkoutKit | pass / pass / pass | iOS pass 29/0/0 | iOS pass 29/0/0 | iOS pass 29/0/0 | iOS pass 29/0/0 |
| Third-party bindings (9 libraries) | 9 / 9 / 9 built | 8 of 8 run pass; one library's apps built, not run | 9 of 9 pass | 8 of 9 pass: one library's app fails 160/1/0 (below) | 8 of 8 run pass; one library's Release app built, not run |
| Internal binding-testing apps (15 libraries) | generator CLI | 14 of 15 pass: one fails 32/1/0 (below) | 14 of 15 pass: the same one fails 32/1/0 | 14 of 15 pass: the same one fails 32/1/0 | 14 of 15 pass: the same one fails 32/1/0 |

Cells are passed/failed/skipped tests. AppIntents has no test app. StoreKit2 reports `UNQUALIFIED` on every lane: its harness passes but withholds qualification because the live App Store sandbox checks cannot run on a simulator. The ActivityKit app skips three tests on the iOS 27.2 simulator under .NET 10 that run on .NET 11 there. The CryptoKit tvOS app built on `net10-xcode27`, but the tvOS 27.2 simulator never finished installing it; the same simulator installed and ran both .NET 11 CryptoKit tvOS apps. One third-party library's apps were built on `net10-xcode26`, and its Release app on `net11-xcode27`, but not run: the shared simulator was held by another job when the checkpoint closed. The MusicUnderstanding row is the smoke project, built against the `net10-xcode27` and `net11-xcode27` libraries.

**Incremental rebuild.** LiveCommunicationKit was built a second time in the same checkout on
`net10-xcode26` and `net11-xcode27`, nothing cleaned: the library rebuilt in 8 s and 6 s (54 s and
75 s clean) and the app in 4 s (54 s and 17 s), and both passed.

### Documentation claims

| Claim | Result | Evidence |
|---|---|---|
| A binding app publishes with NativeAOT on .NET 10 + Xcode 27.2 | true (build only; no device in this checkpoint) | A third-party library's test app published for `ios-arm64` with `PublishAot=true` on `net10-xcode27`: exit 0, an arm64 executable and no managed assemblies in the bundle. The only AOT warning (IL3050) is in the shared test harness. |
| A .NET 11 app consumes packages built with .NET 10 | true | A .NET 11 iOS app (`net11-xcode27`) referencing a third-party binding packed on .NET 10 with the Runtime and Apple packages: the transition check records all three `Verified`, and the app passes Debug (interpreter) and Release (ReadyToRun), 85 passed, 0 failed, 3 skipped each. |
| A package packed with Xcode 27.2 is consumed with Xcode 26.3 | true | The same binding packed on `net10-xcode27` (`021d8406…`), restored and built on `net10-xcode26`: the transition check records it `Verified`. Its test app passes on the iOS 26.3 simulator on Mono: 85 passed, 0 failed, 3 skipped. |
| A versionless `net10.0-ios` binding packs as `net10.0-ios26.0` on both .NET 10 pairings | true | The reverse-callback fixture packs `lib/net10.0-ios26.0/` on Xcode 26.3 and on Xcode 27.2, and the third-party binding packs `lib/net10.0-{ios,macos,tvos}26.0/` on Xcode 27.2. |

### Upgrade from the published packages

The published MusicKit package (`26.2.16`, built on `sdk-v0.20.2`, `8f6117fb…`), consumed with the
candidate's Runtime and Apple packages on each pairing:

- **Restore** succeeds with the `0.21.0-ck.2` labels, which sort below `0.21.0` and so satisfy the
  published package's `SwiftBindings.Runtime [0.20.2, 0.21.0)`. Relabelled as the final `0.21.0`
  (`net10-xcode26`), a consumer that references the Runtime directly restores with `NU1608`; one
  that references only the Apple and MusicKit packages fails with `NU1107`, because the Apple
  package requires Runtime `>= 0.21.0` and MusicKit `< 0.21.0`.
- **Build** fails on every pairing, Debug and Release, with `SWIFTBIND132`: the published assembly
  carries no transition manifest and two of its Swift transitions are not primitive-only (the
  `MusicCatalogSearchSuggestionsRequest` and `MusicLibrarySectionedRequest` initializers, both direct
  Swift-convention imports). No `SWIFTBIND133` applies (nothing is packed).
- **With `<SwiftBindingsTransitionSuppress Include="SwiftBindings.Apple.MusicKit" />`** it builds on
  every pairing (the verdict stays `Refused`, suppressed). The app loads the binding through the new
  Runtime and its calls run: the `RuntimeContract` check accepts the published binding's epoch.
  The suppressed MusicKit test app passes on Mono on both .NET 10 pairings (45 passed, 0 failed, 1
  skipped) and crashes on .NET 11, Debug and Release, after about 40 passing tests, at the search
  request initializer: the shim defect below, which the published package carries too.

### Negative control

The first-party reverse-callback fixture, bound through the packed SDK on `net10-xcode26` in two
copies: as generated, and with one Swift-convention `[UnmanagedCallersOnly]` callback added and
handed to an import no transition guard covers. The doctored copy's pack fails with `SWIFTBIND133`
naming `R4Probe.Doctored.Factory::Body_Callback` (and the package is deleted), and an app consuming
it through a `ProjectReference` fails with `SWIFTBIND132`. The generated copy packs and its app's
transition check records it `Verified`.

### MusicKit on the CoreCLR interpreter x64

`MusicLibrarySectionedRequest<,>()` now routes: on every pairing and every slice family (iOS, Mac
Catalyst, tvOS) the build collects a lowering receipt and its routing sidecar rewrites the
initializer's import to its bridge, and the member's guard is inert. A .NET 11 Debug Mac Catalyst
app for `maccatalyst-x64` (the MusicKit binding outside the ReadyToRun composite, so on the
interpreter) built with the binding `Verified` and, run under Rosetta, ran the routed initializer and passed it (`MusicLibrarySectionedRequest<Artist, Album>()`); the app then stopped with a bus error in a later test, consistent with the MusicKit search-shim defect below (not separately verified on x64).

### Surface on the candidate

Member-level diff of each binding's compiled iOS assembly, listed type by type and member by member:
`sdk-v0.20.2` on Xcode 26.3 against the candidate on Xcode 26.3 (`net10-xcode26`), and the candidate
on Xcode 26.3 against Xcode 27.2 (`net10-xcode27`; `net11-xcode27` generates the same assembly,
member for member). Rows count types and members. Guarded counts are members a transition guard
refuses on some engine; each guard's engines are its own record. The silent-drop checker compares
each module's public Swift ABI with the emitted members and the skip report.

| Package | Rows: sdk-v0.20.2 → 26.3 → 27.2 | sdk-v0.20.2 → 26.3: added, removed, guarded | Parameter renames | Xcode 26.3 → 27.2: lost | Checker rows new on the candidate |
|---|---|---|---|---|---|
| RealityFoundation | 6303 → 6368 → 7735 | 79, 14, 2 (rows above) | 16 | 27 moved by Apple (below) | 0 |
| RealityKit | 324 → 324 → 324 | 1, 1, 0 (rows above) | 0 | 0 | 0 |
| MusicKit | 2700 → 2705 → 2725 | 6, 1, 0 (rows above) | 6 | 0 | 0 |
| AppIntents | 2189 → 2197 → 2584 | 11, 3, 8 (rows above) | 4 | 1 reshaped, 1 obsoleted (Apple, below) | 0 |
| LiveCommunicationKit | 322 → 322 → 402 | 0, 0, 0 | 0 | 0 | 0 |
| Translation | 83 → 83 → 106 | 0, 0, 0 | 0 | 0 | 0 |
| ActivityKit | 150 → 152 → 152 | 2, 0, 0 | 0 | 0 | 0 |
| CryptoKit | 1542 → 1632 → 1661 | 90, 0, 0 | 0 | 0 | 0 |
| FamilyControls | 91 → 91 → 105 | 0, 0, 0 | 0 | 0 | 0 |
| Matter | 34406 → 34406 → 37958 | 0, 0, 0 | 0 | 131 members, 10 types removed by Apple (below) | not run (Objective-C module) |
| MatterSupport | 180 → 180 → 180 | 0, 0, 0 | 0 | 0 | 0 |
| ProximityReader | 1297 → 1296 → 1555 | 0, 1, 0 (row above) | 0 | 3 obsoleted (Apple, below) | 0 |
| RoomPlan | 548 → 549 → 549 | 1, 0, 0 | 1 | 0 | 0 |
| StoreKit2 | 1013 → 1015 → 1213 | 2, 0, 0 (one added member, `VerificationResult<T>.PayloadValue`, is guarded on its own: never public before) | 0 | 0 | 0 on 26.3; 4 on 27.2, all API the 27.2 SDK adds |
| TipKit | 355 → 351 → 353 | 1, 5, 0 (rows above) | 2 | 0 | 0 |
| VisionKit | 273 → 273 → 273 | 0, 0, 0 | 3 | 0 | 0 |
| WeatherKit | 1015 → 1015 → 1015 | 0, 0, 0 | 0 | 0 | 0 |
| WorkoutKit | 363 → 364 → 364 | 1, 0, 0 | 0 | 0 | 0 |
| MusicUnderstanding | new in Xcode 27.2: 27.2 only | — | — | — | — |
| Third-party bindings (9 libraries) | 26365 → 26413 → no loss | 66, 18, 226 (below) | 11 | 0 | 0 (not run on two libraries) |

The rows in "removed" are exactly the member rows recorded earlier in this file; there is no other
removal against `sdk-v0.20.2` in any shipped Apple framework package. The checker's rows on the
candidate are all present at `sdk-v0.20.2` too, in the channels the binding plan records (protocol
requirements and protocol-extension members, raw-value and Codable initializers of enums projected
as C# enums, caseless namespace enums, nested types emitted under an `…Info` name), so no member is
newly dropped without a skip-report entry or an emitted counterpart. The candidate no longer emits
2300 `watchOS` availability attributes across 11 packages (`397bf12d`); they are counted, not listed.

**Third-party bindings.** The downstream third-party libraries were bound from the same inputs with
`sdk-v0.20.2` and with the candidate:

- **Removed, 18 members in four libraries, all unsafe-before:** a `CMTime` timestamp property and
  the two constructors that took it, all three passed as `IntPtr` (`c972ed9c`); a run-loop-mode
  property typed `NSRunLoopMode`, now `NSString` (`133609f3`); five enum-payload accessors whose
  payload is a Swift `URL` (`137e9592`); a Swift-metatype `ValueType` property (`any Any.Type`)
  on five value-provider types, their protocol and its proxy (`c0f36040`); and a `UILayoutPriority`
  parameter and a `UIFont.Weight` property whose carriers had the wrong size (`Int32` for a `Float`
  and a `Double`), now `float` and `double` (`133609f3`).
- **Newly guarded, 226 members in six libraries, all refused-pre-native.** 59 are refused only on
  the CoreCLR interpreter on x64 (reverse callbacks, and lowered signatures whose types the module
  does not know). The other 167 also refuse on Mono and on the CoreCLR interpreter and ReadyToRun
  on arm64 (shapes `SelfRegister` and `LoweredSignature`), so an app on the default iOS runtime
  loses them: two members of one library whose `UIControlEvent` parameter is not in the carrier
  table, and 165 members of a mixed Objective-C and Swift library whose build routes no bridge at
  all (defects below).
- Parameter renames: 11 in four libraries, each a parameter now named after its Swift argument label (the
  overload-naming change, `c2cd4428`).
- No library loses a member between Xcode 26.3 and 27.2, and the checker finds nothing new on any of
  them.

**The Xcode 27.2 losses**, each a change in Apple's 27.2 SDK:

- **RealityFoundation `Audio.Directivity`, `Audio.DistanceAttenuation`** and their `CaseTag`s (27
  rows): Apple added static members to `public enum Audio`, so `Audio` is no longer a caseless
  namespace enum and is emitted as a class; both types reappear nested in it member for member (and
  four `SpatialAudioComponent` members change type identity with them). The C# spelling is
  unchanged, the binary identity is not. The two `AudioFileResource.CreateAsync` overloads the first
  checkpoint saw declined on 27.2 are emitted (`d520dbd9`).
- **Matter**, 131 members of 10 types: the 27.2 SDK's Objective-C headers no longer declare them.
- **AppIntents `IntentFile.DefaultResolverSpecification`** becomes `object` (the 27.2 SDK declares
  its `Specification` as an opaque result type), and `AppIntentError.Unrecoverable.Unknown` is
  `[Obsolete]` (deprecated by Apple). The 35 `…CsmExtensions` types the first checkpoint lost on
  27.2 are emitted (`e69a1f84`).
- **ProximityReader**, three `NameComponents` members are `[Obsolete]`, deprecated by Apple.

No other package loses a member on Xcode 27.2.

### Defects

The first checkpoint's defects, re-measured on `5ab97b23`:

| Defect | Status | Receipt |
|---|---|---|
| A closure with an `UnsafePointer<T>` parameter got a wrapper adapter that did not compile, failing the whole SDK binding with `SWIFTBIND051`. | closed | `643c6b00`. Every package built on every pairing, and the negative-control fixture packs with no `SWIFTBIND051`. |
| Module selectors in the Xcode 27.2 interfaces cost AppIntents 35 types. | closed | `e69a1f84`. AppIntents on Xcode 27.2 removes no type against 26.3 (table above). |
| The default-parameter overload emitter declined 2 RealityFoundation constructors on Xcode 27.2. | closed | `d520dbd9`. RealityFoundation on Xcode 27.2 loses only the 27 moved `Audio` rows. |
| The lowering-receipt wrapper's fat simulator slice was named `ios-arm64-simulator`. | closed in the packed layout | `8f54da9f`. Every package built here consumed its wrapper; validate's PackGate was not run in this checkpoint. |
| validate pins Apple-framework targets to platform 26.2 on the Xcode 27.2 profiles. | open, not re-measured | The fix (`20b7a7f8`, `9d3f34c8`) is on the candidate; validate was not run in this checkpoint. |
| The downstream MusicKit build collected no lowering receipt, so `MusicLibrarySectionedRequest<,>()` shipped guarded. | closed | Routed on every pairing and slice family (above). |

Found in this checkpoint:

| Defect | Pairings | Effect | Owning component | Status |
|---|---|---|---|---|
| The downstream MusicKit package's hand-written search shims declare the UTF-8 length `int` in C# (`CatalogSearchRequestInit`, `LibrarySearchRequestInit`, `CatalogSearchSuggestionsRequestInit`, `[LibraryImport]`, cdecl) while the Swift `@_cdecl` functions take `Int`. The arm64 calling convention leaves the upper 32 bits of a 32-bit argument unspecified: the Mono apps pass, while under the CoreCLR interpreter and ReadyToRun Swift reads a garbage length (`SIGBUS` in `String.init(decoding:as:)` under `SBW_MusicKitShims_CatalogSearchRequest_Init`). Repro: `MusicCatalogSearchRequest.Create("rush", MusicCatalogSearchTypes.Album \| MusicCatalogSearchTypes.Artist)` in any .NET 11 iOS or tvOS simulator app, Debug or Release. The published `26.2.16` package carries the same shim. | `net11-xcode27`, Debug and Release, iOS and tvOS | the MusicKit test app crashes; every search request initializer is unusable on .NET 11 | downstream MusicKit package (hand-written shim) | open, release stop for MusicKit on .NET 11 |
| `Tips.OptionsBuilder.BuildFinalResult` (3 specializations) is withdrawn with its unsound base (`262ad429`): neither emitted nor in the skip report. | all | 3 members, silent | `ConcreteProtocolSpecializationEmitter` | open (row above) |
| Packages built on `sdk-v0.20.2` carry no transition manifest; any whose Swift transitions are not all primitive fails a consumer build on the new Runtime with `SWIFTBIND132` until it is suppressed or rebuilt. Relabelled as the final `0.21.0`, the published MusicKit package's `SwiftBindings.Runtime [0.20.2, 0.21.0)` also conflicts with the Apple package's `>= 0.21.0` (`NU1107`). | all | every published Apple framework package with a non-primitive Swift transition | consumer transition check (by design) × downstream package release order | open: the downstream packages need a rebuild on the candidate before or with the release |
| Six members of a third-party library's error factory (public Swift API returning `any Error`, through the `_optbuf` wrapper) import the wrapper with a 40-byte `ExistentialContainer1` result, which .NET returns indirectly, while the wrapper returns the boxed error as one pointer. The build's own lowering judgement records the contradiction ("the managed signature takes an indirect result …; the callee returns ptr directly"), yet the member stays a guarded direct import whose only shape, `LoweredSignature`, is refused on the CoreCLR interpreter x64 alone. Cause 2's disposition above says a plan the receipt contradicts stays fatal; here it falls back to the wrong call on Mono, NativeAOT and CoreCLR. Present at `sdk-v0.20.2` as well (same import and wrapper); read from both sides, not executed. Repro: a public Swift method with an `Optional` parameter returning `any Error`, bound through the SDK. | all | 6 members make a mismatched native call on every engine but x64 interpreter | generator (`any Error` result on the `_optbuf` wrapper path); lowering judgement's fallback for a contradicted plan | open, release stop (unauthorized native transition) |
| A framework built with testing enabled exports its internal declarations, and the generator binds them as public C# members (gates 3c and 3d in `MemberValidationPipeline`, arm 2b in `WrapperValidation`), against `scope-boundaries.md` ("internal members … should not be bound"). Their plans are refused as `NotPublicFromInterface` (cause 3 above), so nothing can route them. In one third-party library family 165 members refuse on Mono and on CoreCLR without a JIT on arm64, every Mono app included, where `sdk-v0.20.2` called them unguarded; 159 of its 179 guarded transitions are `NotPublicFromInterface` refusals, the rest a carrier-table gap, an `Any` argument, an unknown result type or the result mismatch above. Repro: an internal synchronous method on a public class of a framework built with `-enable-testing`, bound through the SDK with default settings. | all | 165 members throw before native work on Mono and arm64 CoreCLR without a JIT | generator emission policy for internal members | open: owner decision (drop them, emit them `internal`, or keep them guarded and record it as a known limitation) |
| Two members of a third-party library whose `UIControlEvent` parameter is not in the carrier table cannot be routed and refuse on Mono and arm64 CoreCLR without a JIT (shapes `SelfRegister`, `LoweredSignature`). | all | 2 members, guarded | carrier table | open |
| The generator CLI's output (the generated csproj, as the internal binding-testing apps build it) collects no lowering receipt and routes nothing, so every bridge plan stays a pending guarded direct import: 173 pending guarded transitions in 12 of those 15 libraries, 99 of them with `SelfRegister`, which throw on Mono. One app's test calls one of them and fails on Mono with `SwiftTransitionUnsupportedException` ("needs a native bridge"); `sdk-v0.20.2` made the call unguarded. Repro: generate any library with a public class method through the CLI, build the generated csproj and call the method on Mono. | all | 99 members throw on Mono in a CLI-generated binding | generated csproj (no receipt collection or routing outside the SDK) | fixed on `xcode27-generation-20`: a standalone `--xcframework` run collects the receipt and routes with the SDK's defaults (`--no-swift-bridge-routing` opts out), gated by the `--bridge-consumer` `cli` mode. Regenerated with the fix, the 15 libraries keep no pending transition (173 before, 0 after; 109 members routed) and 106 stay refused with a recorded reason, 69 of them internal members of testing-enabled frameworks (row above). The failing app's member is one of those, so that app still fails 32/1/0 on Mono. |
| The VisionKit test app's `ImageAnalyzer.AnalyzeAsync(UIImage, Configuration)` did not complete on .NET 11 in the first Debug and Release runs (iOS 27.2 simulator): the test's 30 s wait timed out. A second Debug run of the same build, an hour later, passed it (42 passed, transcript read back). The same app passes on Mono on the same simulator (`net10-xcode27`, 42 passed). The member is a cdecl `_async` wrapper that starts a Swift `Task` and reports through a cdecl completion callback; the test awaits it from app launch, on the UIKit synchronization context. The cause is not established: the thread sample was taken on the run that passed, and the failing runs fell in a period of heavy memory pressure on the host, so a load-sensitive completion path and a 30 s budget too short for it under the CoreCLR interpreter are both open. A third-party library's test app shows the same symptom on .NET 11 Debug only (an async callback-delivered result never arrives within 30 s; it passes on Release and on Mono), possibly the same cause. Repro: the VisionKit test app on the iOS 27.2 simulator under `net11-xcode27`. | `net11-xcode27` | 1 test fails in each app, intermittently in one | not established (generated async wrapper or its completion dispatch under CoreCLR) | open |

### Release stops

Measured against the release criteria (each row is in the tables above):

1. **Failed required lane, supported package:** the MusicKit package crashes on every .NET 11 lane
   (the downstream shim's `int`/`Int` mismatch); the published `26.2.16` package crashes the same
   way, so it is not a regression of the candidate, but MusicKit is not releasable on .NET 11.
2. **Native transition the evidence contradicts:** six third-party error-factory members make a
   call the build's own lowering judgement records as mismatched, unguarded on Mono, NativeAOT and
   CoreCLR (present at `sdk-v0.20.2` too).
3. **Loss of previously shipped API:** 165 members of one third-party library family now throw on
   Mono (internal Swift members the generator binds but cannot route); explained here, but whether
   to ship them guarded, drop them or make them `internal` is an owner decision.
4. **Member neither emitted nor in the skip report:** the three TipKit
   `Tips.OptionsBuilder.BuildFinalResult` specializations.
5. **Upgrade path:** every published Apple framework package with a non-primitive Swift transition
   fails a consumer build on the new Runtime (`SWIFTBIND132`), and at the final `0.21.0` label the
   published packages' Runtime range conflicts with the Apple package (`NU1107`); the downstream
   packages need a rebuild on the candidate released with or before it.
6. **Failed required lane, supported package:** the VisionKit test app failed on both .NET 11 lanes
   (`ImageAnalyzer.AnalyzeAsync` did not complete in 30 s) and passed on a second Debug run; a
   third-party app failed the same way on .NET 11 Debug. Intermittent, cause not established.
7. **Previously shipped API that now throws, CLI path:** fixed on `xcode27-generation-20`: the
   generator CLI's csproj now routes like the SDK, and no internal binding-testing library keeps a
   pending transition. The one internal app still fails on Mono because its test calls an internal
   member of a testing-enabled framework, which stop 3's owner decision covers.

No unauthorized transition, unexplained loss or silent drop was found in the BindingTests corpus,
`SwiftBindings.Runtime`, `SwiftBindings.Apple` or the Apple framework packages beyond the rows
above, and every Apple framework package and its test apps built on every pairing.
