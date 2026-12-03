// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

// Umbrella header for the pure-ObjC clang-module BindingTests fixture (W-1). This is the
// first authored `module.modulemap` fixture in the harness — the durable regression gate
// for the generator behaviors a pure-ObjC clang-umbrella library (e.g. a map-rendering SDK) depends on.
// Each interface/protocol below is one deliberately-shaped generator stress case; see the
// per-shape comments. Asserted by behavior from RuntimeTestsApp/ObjCInterop.

#import <Foundation/Foundation.h>
// UIKit is imported for Shape 7's UIApplicationState (a UIKit NS_ENUM). It also brings the
// wider UIKit surface into the clang module, which the parser's platform-stub filter drops.
#import <UIKit/UIKit.h>

NS_ASSUME_NONNULL_BEGIN

// MARK: - Shape 1 — a selector exposed as BOTH a property and a method.
//
// `tally` is a readonly property (getter selector `tally`) AND a redeclared method with the
// identical selector. bgen sees two members that flatten onto ONE ObjC selector; the emitter
// must collapse them to a single registration, or the .NET ObjC registrar aborts at launch
// ("cannot register selector 'tally' twice"). Round-trips a known value.
@interface OUCounter : NSObject
@property (nonatomic, readonly) NSInteger tally;
- (NSInteger)tally;
@end

// MARK: - Shape 2 — a `static inline` C function alongside a real exported C function.
//
// `OUInlineSquare` has internal linkage (no exported symbol): binding it would emit a dead
// P/Invoke that fails to link. `OUExportedTriple` is a genuine exported symbol and must bind
// via `DllImport("__Internal")`. The generator must exclude the inline one and keep the export.
static inline int32_t OUInlineSquare(int32_t x) { return x * x; }
extern int32_t OUExportedTriple(int32_t x);

// MARK: - Shape 3 — an ObjC protocol used as a collection element (`NSArray<id<Foo>>`).
//
// `makeElements` returns `NSArray<id<OUElement>>`. The element projects to the C# interface
// `IOUElement` and must round-trip with no double-`I` collapse (`IIOUElement`) and no
// InvalidCastException marshalling the array elements back as the protocol type.
@protocol OUElement <NSObject>
- (NSString *)describeElement;
@end

@interface OUElementBox : NSObject <OUElement>
- (instancetype)initWithName:(NSString *)name;
@end

@interface OUContainer : NSObject
- (NSArray<id<OUElement>> *)makeElements;
@end

// MARK: - Shape 4 — a delegate protocol with an OPTIONAL callback.
//
// `OUNotifier` calls back into its weak `listener` only when the optional selector is
// implemented. A C# subclass overriding `DidReceiveValue:` and installing itself as the
// listener must have its override invoked when `emit:` fires — ObjC→C# reverse dispatch.
@protocol OUListener <NSObject>
@optional
- (void)didReceiveValue:(NSInteger)value;
@end

@interface OUNotifier : NSObject
@property (nonatomic, weak, nullable) id<OUListener> listener;
- (void)emit:(NSInteger)value;
@end

// MARK: - Shape 5 (ML-1 regression, test-only) — a bare property name that collides with the
// FIRST selector segment of an unrelated multi-keyword method.
//
// `camera` (a property → C# `Camera`) sits alongside `camera:fittingX:edgePadding:` (a method
// whose first selector segment is also `camera`). The property must keep `Camera`; the method
// must disambiguate to a distinct C# name. This is a DIFFERENT collision than Shape 1
// (same-selector-as-both) and guards commit 3e5a0a5e (a silent regression once already).
@interface OUCamera : NSObject
@property (nonatomic, readonly) NSInteger altitude;
- (instancetype)initWithAltitude:(NSInteger)altitude;
@end

@interface OUMapView : NSObject
@property (nonatomic, strong) OUCamera *camera;
- (OUCamera *)camera:(NSInteger)bounds fittingX:(NSInteger)x edgePadding:(NSInteger)padding;
@end

// MARK: - Shape 6 — a block whose RETURN type is a protocol (`id<OUElement>`).
//
// `OUElementFactory` is a block that RETURNS `id<OUElement>` — the exact shape of Google
// AdMob's mediation `...LoadCompletionHandler` (which returns `id<...AdEventDelegate>`).
// bgen marshals a block's return value through `Runtime.RetainAndAutoreleaseNSObject(NSObject?)`,
// so the generator MUST widen a protocol-typed block RETURN to `NSObject`; emitting the interface
// `IOUElement` in that slot fails to compile (CS1503) in the generated Trampolines.g.cs. Block
// PARAMETER protocol types are unaffected (Shape 3's `NSArray<id<OUElement>>` covers reading a
// protocol back in). `runFactory:` invokes the block and round-trips the produced element's text.
typedef id<OUElement> _Nonnull (^OUElementFactory)(NSInteger index);

@interface OUFactoryHost : NSObject
- (NSString *)runFactory:(OUElementFactory)factory;
@end

// MARK: - Shape 7 (A2) — members whose signatures reference standard Apple value types that were
// absent from the ObjC type registry.
//
// `NSDataReadingOptions`, `NSURLSessionTaskState`, `UIApplicationState` (enums) and
// `NSOperatingSystemVersion` (a Foundation struct) were all unresolvable, so any ObjC member using
// them was silently dropped as `ObjCSkipReason.UnresolvableType` — genuinely-public API vanishing
// with no persisted diagnostic. Registering them (objc-type-mappings.json) closes the gap; these
// members are the durable proof it stays closed: each must bind AND the emitted C# must resolve the
// type against Microsoft.iOS (Foundation/UIKit). Note the `URL`→`Url` acronym on the projected
// `NSUrlSessionTaskState`. Round-trips a known value per type.
@interface OUSystemTypes : NSObject
- (NSOperatingSystemVersion)minimumVersion;
- (BOOL)acceptsReadingOptions:(NSDataReadingOptions)options;
- (NSURLSessionTaskState)currentTaskState;
- (UIApplicationState)preferredApplicationState;
// NSJSONReadingOptions / NSJSONWritingOptions are the exact JSON-utility surface of a social-login SDK's type-utility class
// (JSONObjectWithData:options: / dataWithJSONObject:options:); they exercise the same objcValueTypes
// registry path, projected with the JSON→Json acronym.
- (NSJSONReadingOptions)defaultReadingOptions;
- (NSJSONWritingOptions)defaultWritingOptions;
@end

// MARK: - Shape 8 — declarations the emitter RENAMES, and the native identity that must survive.
//
// Two independent rename paths change the C# DECLARATION name while the Objective-C runtime name
// must stay put behind `[BaseType(..., Name=)]` / `[Protocol(Name=)]`. This is the one class of
// defect in our half of the ObjC pipeline that a compiler cannot see: drop or misspell the `Name=`
// and the binding still COMPILES, the type merely registers under its managed spelling,
// `objc_getClass` returns nil, and the first message send fails. Only a running test catches it,
// which is why these shapes are here and not emitter unit tests. Every OTHER rename defect
// (a reference left on the raw spelling, a dangling `instancetype`, a duplicated member) is a
// hard compile error and is gated by the unit suite plus the compile gate.

// 8a — the class/protocol clash suffix: `OUBadge` is BOTH a class and a protocol, the shape
// `NSObject` itself has. The class keeps the bare managed name (it carries the superclass); the
// protocol's managed interface is renamed `IOUBadgeProtocol`. This rename is NOT gated on the NS
// prefix, so it fires under the fixture's own prefix.
@protocol OUBadge <NSObject>
- (NSString *)badgeLabel;
@end

@interface OUBadge : NSObject <OUBadge>
- (instancetype)initWithLabel:(NSString *)label;
// Asks the question from the ObjC side, which is the only side that can answer it: does a MANAGED
// adopter of the renamed `IOUBadgeProtocol` register as conforming to the NATIVE protocol `OUBadge`?
// That holds only while `[Protocol(Name = "OUBadge")]` survives the rename — drop it and the
// registrar files the conformance under the managed spelling and this returns NO. Asking the
// C# instance instead would prove nothing: the fixture's own class declares the conformance in
// Objective-C, so it answers YES no matter what the binding says.
+ (BOOL)acceptsBadge:(id<OUBadge>)candidate;
@end

// 8b — the .NET acronym convention (`NSURL*` → `NSUrl*`), which fires ONLY on NS-prefixed names,
// so this fixture deliberately borrows the prefix; no Foundation type of this name exists. Both
// `instancetype` returners resolve to the class's DECLARATION name — emitting the raw ObjC
// spelling in that slot dangles (CS0246) — and the renamed class must still answer to native
// `NSURLBadgeBox`, which the test asserts against `objc_getClass` directly.
@interface NSURLBadgeBox : NSObject
@property (nonatomic, copy) NSString *tag;
+ (instancetype)defaultBox;
- (instancetype)reboxWithTag:(NSString *)tag;
@end

// 8c — a renamed DELEGATE protocol behind a weak `delegate` property: the WeakDelegate pattern.
// bgen generates a `[Model]` CLASS from the protocol declaration, and the `[Wrap]` half of the
// pattern is typed by that class (bare name, NOT `I`-prefixed), so the wrap must use the renamed
// spelling or it dangles. A managed subclass installed as the delegate must have its override
// invoked — proving the renamed protocol kept its native registration in both directions.
@protocol NSURLBadgeObserver <NSObject>
@optional
- (void)badgeDidChange:(NSString *)tag;
@end

@interface NSURLBadgeEmitter : NSObject
@property (nonatomic, weak, nullable) id<NSURLBadgeObserver> delegate;
- (void)changeBadge:(NSString *)tag;
// The same managed→native conformance question for the renamed `[Model]` class: the callback firing
// alone would NOT prove `[Protocol(Name = "NSURLBadgeObserver")]` survived, because the member's own
// `[Export("badgeDidChange:")]` is what makes `respondsToSelector:` true, independent of the
// protocol's registered name. This asks the protocol directly.
- (BOOL)delegateConformsToObserverProtocol;
@end

// MARK: - Shape 9a — a system struct whose PUBLIC name is a typedef over a differently-named
// record tag.
//
// Foundation spells the range struct `typedef struct _NSRange NSRange;`. The header says `NSRange`,
// clang's desugared spelling is the private tag `_NSRange`, and that typedef reaches the generator
// through the system-header typedef set — so a naive typedef hop rewrites every member below to
// `_NSRange`, a name no platform assembly declares. The member then fails the api-definition
// resolvability gate and is silently DROPPED, which is exactly how a real map framework loses its
// whole range-editing surface (coordinate get/replace/remove by range, plus range-carrying delegate
// callbacks). Both parameter and return position are covered, and two same-typed parameters guard
// the multi-parameter case. Round-trips known values so the struct's field layout is asserted, not
// just its name.
@interface OURangeSugarTypes : NSObject
- (NSRange)rangeWithLocation:(NSUInteger)location length:(NSUInteger)length;
- (NSUInteger)endOfRange:(NSRange)range;
- (NSUInteger)combinedLengthOfRange:(NSRange)first andRange:(NSRange)second;
// A settable property of that same struct type, in property position rather than parameter or
// return position. The ObjC bridge projects a C struct onto the platform assembly's own value
// type, so the projected property is a real C# struct — writing a field through the getter is a
// compile error, not the silent copy-mutation a Swift struct property allows. Pins that
// difference between the two lanes.
@property (nonatomic, assign) NSRange span;
@end

// MARK: - Shape 9b — members typed by Apple SDK enums the platform assembly already declares.
//
// An Apple SDK enum is invisible to the parser's SDK type-name provenance (which collects classes
// and protocols), so before the system-enum vocabulary existed a member typed by one had nothing to
// resolve against and was dropped exactly like Shape 9a's. `NSComparisonResult` (Foundation) and
// `UIUserInterfaceStyle` (UIKit) are deliberately from two different frameworks, so the emitted
// `using` for each owning namespace is exercised, not just one. Neither type is reachable through
// the older value-type registry Shape 7 guards — these bind purely through the enum vocabulary.
@interface OUSystemEnumTypes : NSObject
- (NSComparisonResult)compareLength:(NSUInteger)length toLength:(NSUInteger)other;
- (UIUserInterfaceStyle)preferredInterfaceStyle;
- (BOOL)acceptsInterfaceStyle:(UIUserInterfaceStyle)style;
@end

// MARK: - Shape 10 — a category on a system class mixing class methods with INSTANCE properties.
//
// The boxing/unboxing category shape: the boxing half is class methods, the unboxing half is
// instance properties. bgen compiles a `[Category]` into a static extension class, which cannot
// hold an instance PROPERTY (CS0708) but does hold an instance METHOD (it becomes an extension
// method carrying the receiver) — so the instance properties are projected onto accessor methods
// (`GetOu_spanValue()` / `SetOu_spanRank(…)`) rather than dropped. Filtering them out instead
// silently deletes half a library's surface: consumers could box and never unbox. This shape is
// here because the ONLY proof the projection is legal is bgen itself accepting it, which the
// compile gate runs; the emitter unit tests cover the projection's shape and its skip records.
@interface NSValue (OUBoxing)
+ (NSValue *)ou_valueWithSpan:(double)span;
// The element-pointer + `count:` pair (Shape 12) on a category CLASS method — the two mechanisms
// crossing. The pair is rendered `[Internal]` under an underscored name because consumers are meant
// to call an array-shaped overload instead, and a category has no partial class to put that overload
// in; the receiver-free forwarder is the only member left that can publish it. Without one the whole
// member drops, so a category factory taking a run of values is unreachable.
+ (NSValue *)ou_valueWithSpans:(const double *)spans count:(NSUInteger)count;
// Readonly — projects to a getter method alone.
@property (nonatomic, readonly) double ou_spanValue;
// Read-write — projects to the getter/setter method pair, on the property's real selectors.
@property (nonatomic, assign) NSInteger ou_spanRank;
@end

// MARK: - Shape 11 — a subclass re-declaring an inherited property, under a narrowing conformance.
//
// ObjC headers routinely re-declare an inherited property to restate a protocol conformance, and
// bgen generates a class binding as a real C# class deriving from its `[BaseType]` — so re-emitting
// the member HIDES the inherited one: CS0108 in every consumer build, and, when the re-declaration
// narrows a read-write base to readonly, the setter becomes unreachable through a subclass-typed
// variable.
//
// `title` is that narrowing case, and dropping the subclass copy is not enough on its own: bgen
// also inlines the members of the protocols in a class's OWN conformance list into the generated
// class, so `OUTitled`'s read-only `title` lands on `OUPolyShape` anyway and shadows the inherited
// setter — assigning through an `OUPolyShape`-typed variable then fails to compile (CS0200). The
// emitter therefore re-declares the member explicitly with the base's read-write accessor set,
// which pre-empts the inline. `rank` is the plain widening case (the subclass member is genuinely
// wider, so it emits over the inherited member). Both carry the `new` keyword, and whether bgen
// accepts `[New]` on a property is only answerable by running it, which is what the compile gate
// does here; that the setter is REACHABLE from the subclass is what the runtime test asserts.
@protocol OUTitled <NSObject>
@property (nonatomic, copy, readonly) NSString *title;
@end

@interface OUShape : NSObject
@property (nonatomic, copy) NSString *title;
@property (nonatomic, readonly) NSInteger rank;
@end

@interface OUPolyShape : OUShape <OUTitled>
// Narrowed to readonly to satisfy OUTitled — must NOT narrow the binding's surface. clang itself
// flags this line (-Wproperty-attribute-mismatch); the warning IS the shape under test, and it is
// exactly what real headers ship.
@property (nonatomic, copy, readonly) NSString *title;
// Widened to read-write — a genuine addition, so it emits over the inherited member.
@property (nonatomic, assign) NSInteger rank;
@end

// A second subclass that adopts the narrowing protocol WITHOUT re-declaring the property at all —
// the conformance alone is what makes bgen inline the read-only view, so the setter has to survive
// here too. (Both spellings ship side by side in the wild; a map-rendering framework's shape
// hierarchy declares its overlay geometries this way.)
@interface OUQuietPolyShape : OUShape <OUTitled>
@end

// MARK: - Shape 12 — a C array of value types passed as an element pointer + `count:` pair.
//
// A pointer to a value type is structurally identical whether it addresses ONE value or the FIRST
// ELEMENT of an array; only the selector's `count:` keyword tells them apart. Getting that wrong is
// silent: projected as a C# `out`, the pointer parameter zeroes the caller's storage before the
// call, so an input array arrives as zeros and an output array is written past its one-element
// slot. Nothing about that fails to compile, which is why the shape is fixtured here rather than
// left to the type mapper's unit coverage. (Found in the wild on a map-rendering framework's
// polyline/polygon constructors, which take `const CLLocationCoordinate2D *` + `count:`.)
@interface OUPointBuffer : NSObject

@property (nonatomic, readonly) NSInteger storedCount;

// 12a — const element pointer + count on a class factory: read-only input, the canonical array shape.
+ (instancetype)bufferWithPoints:(const CGPoint *)points count:(NSUInteger)count;

// 12b — the same pair on an instance method, followed by a value-type parameter that has to pass
// straight through the generated array overload untouched.
- (void)appendPoints:(const CGPoint *)points count:(NSUInteger)count scaledBy:(CGFloat)scale;

// 12c — a MUTABLE element pointer + count: a caller-allocated output buffer the callee fills. The
// pair is still an array — an `out` here would hand the callee room for one element to write
// `count` of.
- (void)copyPointsInto:(CGPoint *)points count:(NSUInteger)count;

// 12d — a const element pointer with NO count sibling. Read-only, so it cannot be an `out`, and
// nothing identifies it as an array either: the member has no sound projection and must drop out of
// the binding with a recorded skip rather than ship as a callable that corrupts its argument.
- (CGFloat)distanceFromOrigin:(const CGPoint *)point;

// 12e — the positive control for the projection that stays: a single MUTABLE element pointer with no
// count really is one caller-allocated slot, and remains an `out` parameter.
- (BOOL)tryFirstPoint:(CGPoint *)outPoint;

// Readback for the round-trip assertions.
- (CGFloat)sumOfX;

@end

// MARK: - Shape 13 — exported `extern` constants of every width class.
//
// A constant only binds if its `[Field]` lands in `ApiDefinition.cs`: bgen synthesizes the
// `Dlfcn.Get*` reader ONLY for api-definition inputs, so the same declaration in a core source
// compiles to a get-only auto-property that returns null/zero forever — no compile error, no
// warning. Every value below is deliberately unequal to its symbol name so a null read or an
// echoed-name read cannot fake a pass.

// 13a — the plain `NSString * const` case, the shape third-party ObjC libraries use for
// notification names and dictionary keys.
extern NSString * const OUDefaultChannelName;

// 13b — the NS_TYPED_EXTENSIBLE_ENUM shape: a constant typed by a typedef OF `NSString *`
// rather than by `NSString *` directly. Binding it requires resolving the typedef chain before
// deciding the field type; treating the typedef as an unknown type drops the constant.
typedef NSString *OUEventName NS_TYPED_EXTENSIBLE_ENUM;
extern OUEventName const OUEventNameLaunch;

// 13c — `NSInteger`, which is already pointer-width in the mapping table.
extern NSInteger const OUMaxRetryCount;

// 13d — C `long`. Pointer-width on every Apple target, and `Dlfcn` has no fixed-width 64-bit
// reader, so the constant path must promote it to `nint` or lose the constant entirely.
extern long const OUNativeWidthTicks;

// 13e — the negative control for 13d: `int64_t` is fixed-width by definition, so it must NOT be
// promoted to `nint`. There is no `Dlfcn` reader for it, so it drops with a recorded skip — the
// honest outcome, and proof the promotion is keyed on the source spelling rather than on the
// mapped C# type (both spellings map to C# `long`).
extern int64_t const OUFixedWidthTicks;

// 13f — a floating-point constant.
extern double const OUScaleFactor;

// 13g — a struct-typed constant. `Dlfcn` has no reader for an arbitrary struct, so this drops
// with a recorded skip rather than emitting a field that cannot be backed.
extern CGSize const OUDefaultTileSize;

// MARK: - Shape 14 — an NS_ENUM whose cases share a prefix that is NOT the enum's own type name.
//
// The classic ObjC idiom repeats the type name on every case (`OUSourceKindMapRaster`), and that is
// what the prefix strip has always keyed on. Real headers also ship the shape below: the cases carry
// only the MODULE's tag (`OU`), so the type-name strip cannot fire and every case used to keep the
// tag in its C# name. Stripping the longest COMMON prefix of the case set instead would be worse
// than doing nothing — here that prefix is `OUMap`, so the members would be `Raster`/`Vector`/`grid`,
// and adding one upstream case (`OUSatellite`) would collapse the prefix to `OU` and silently RENAME
// all three. The tag is the stable choice: it comes from the module, not from which cases exist.
// Shape observed in a mapping SDK's tile-source enum.
typedef NS_ENUM(NSInteger, OUSourceKind) {
    OUMapRaster = 0,
    OUMapVector = 1,
    OUMapgrid = 2,
};

@interface OUSourcePicker : NSObject
- (OUSourceKind)nextAfter:(OUSourceKind)kind;
@end

// MARK: - Shape 15 — a delegate protocol whose first selector segment carries SEMANTICS, not just
// the receiver.
//
// `chartView:didSelectIndex:` is the textbook shape: segment 0 is nothing but the receiver, so
// dropping it whole is right. `chartViewDidFailRenderingChart:withReason:` is equally common in
// Apple's own headers, and there the drop threw away `DidFailRenderingChart` and named the method
// `WithReason`. Only the receiver token is peeled now, so the two coexist as
// `DidFailRenderingChartWithReason` and `DidSelectIndex`.
@class OUChartView;

@protocol OUChartViewDelegate <NSObject>
@optional
- (void)chartViewDidFailRenderingChart:(OUChartView *)chartView withReason:(NSString *)reason;
- (void)chartView:(OUChartView *)chartView didSelectIndex:(NSInteger)index;
@end

@interface OUChartView : NSObject
@property (nonatomic, weak, nullable) id<OUChartViewDelegate> delegate;
- (void)failWithReason:(NSString *)reason;
- (void)selectIndex:(NSInteger)index;
@end

// Compiler-owned method/property ownership and expanded pointer direction contracts.
#define OU_INPUT_OUTPUT inout
@interface OUOwnershipToken : NSObject
- (int)answer;
@end
@interface OUOwnershipOracle : NSObject
+ (OUOwnershipToken *)ownedFactory __attribute__((ns_returns_retained));
+ (OUOwnershipToken *)newToken;
+ (OUOwnershipToken *)familyFactory __attribute__((objc_method_family(new)));
+ (OUOwnershipToken *)borrowedFactory __attribute__((ns_returns_not_retained));
+ (OUOwnershipToken *)newBorrowed __attribute__((ns_returns_not_retained));
+ (void)consume:(OUOwnershipToken * __attribute__((ns_consumed)))value;
+ (int)inspect:(OUOwnershipToken *)value;
+ (int)deallocCount;
+ (void)increment:(inout int *)value;
+ (void)incrementMacro:(OU_INPUT_OUTPUT int *)value;
+ (int)readValue:(in int *)value;
+ (void)writeValue:(out int *)value;
@property(class, readonly, getter=newProperty) OUOwnershipToken *familyProperty;
@end

// MARK: - Shape 16 — a typedef that names a C function TYPE, used through a pointer.
//
// `typedef int32_t OUBinaryOp(int32_t, int32_t);` has no `(*)`: the pointer is written at each use
// (`OUBinaryOp *op`). Clang prints the typedef's underlying type as `int32_t (int32_t, int32_t)`,
// and before the parser recognized that spelling the declarator text flowed straight into
// StructsAndEnums.cs as a C# type name, which does not parse — one such function fails the whole
// binding. OpenSSL-family C libraries declare their ex-data callbacks exactly this way. Covered in
// parameter and struct-field position; the function is invoked through a managed
// UnmanagedCallersOnly pointer, so the address is asserted to arrive callable, not just to compile.
typedef int32_t OUBinaryOp(int32_t lhs, int32_t rhs);

struct OUOpTable {
    OUBinaryOp *op;
    int32_t bias;
};
typedef struct OUOpTable OUOpTable;

extern int32_t OUApplyBinaryOp(OUBinaryOp *op, int32_t lhs, int32_t rhs);
extern int32_t OUApplyOpTable(OUOpTable table, int32_t lhs, int32_t rhs);

// MARK: - Shape 17 — pointers to C records, arrays of arrays, and a function returning a function
// pointer.
//
// A pointer to a C struct is an address, whatever the struct is. The mapping used to drop the
// indirection and name the record, so `OUTally *` bound as the record BY VALUE: an opaque handle
// became an empty C# struct handed over where the callee reads an address, a system record
// (`FILE *` → `__sFILE`) named a type C# never declares, and two records that point at each other
// became a struct layout cycle. Only the last two stopped the build; the first compiled and was
// silently wrong. Covered through a typedef'd name, the tag-spelled `struct X *`, a return, struct
// fields (including the mutual pair) and a system record. The same C libraries declare
// multi-dimensional fixed arrays in their structs (`uint32_t subkeys[16][2]`) and getters that
// return a function pointer, which clang spells with the function's own parameter list nested
// inside the returned pointer's declarator.
typedef struct OUTally OUTally;

extern OUTally *OUTallyCreate(int32_t start);
extern int32_t OUTallyIncrement(OUTally *tally);
extern void OUTallyDestroy(struct OUTally *tally);

struct OUNodeList;

typedef struct OUNode {
    int32_t value;
    const struct OUNodeList *owner;
} OUNode;

typedef struct OUNodeList {
    OUNode *nodes;
    int32_t count;
} OUNodeList;

extern OUNodeList *OUNodeListCreate(int32_t count);
extern int32_t OUNodeListSum(const OUNodeList *list);
extern int32_t OUNodeListOwnerIsList(const OUNodeList *list);
extern void OUNodeListDestroy(OUNodeList *list);

extern FILE *OUOpenNullStream(void);
extern int32_t OUCloseStream(FILE *stream);

typedef struct OUMatrix {
    uint32_t cells[3][2];
} OUMatrix;

extern uint32_t OUMatrixCell(const OUMatrix *matrix, int32_t row, int32_t column);

extern int32_t (*OUGetSubtractOp(void))(int32_t lhs, int32_t rhs);

// MARK: - Shape 18 — pointers to values outside a parameter.
//
// A parameter spelled `int32_t *` binds as `out int`, but the same star in a struct field, a
// return or a block parameter has no such projection. The mapping used to drop it there and bind
// the pointee's name, which compiles: `const char *label` became a one-byte field, `int32_t *slot`
// an int, a C-string return a byte, and a block's `BOOL *stop` a bool the block could never write
// back through. Every one of them is an address.
typedef struct OULabeledSlot {
    const char *label;
    int32_t *slot;
} OULabeledSlot;

extern OULabeledSlot OULabeledSlotMake(int32_t initial);
extern int32_t OULabeledSlotBump(OULabeledSlot slot);
extern const char *OUFixtureLabel(void);

@interface OUValueWalker : NSObject
- (int32_t)walkUpTo:(int32_t)count visitor:(void (^)(int32_t value, BOOL *stop))visitor;
@end

// MARK: - Adopted delegate collisions and class initialization (issues #47 / #48).
@protocol OULoadDelegate <NSObject>
- (NSInteger)didLoad:(NSInteger)value withAdInfo:(NSInteger)info;
@end
@protocol OUInteractionDelegate <NSObject>
- (NSInteger)didRecordImpression:(NSInteger)value withAdInfo:(NSInteger)info;
@end
@protocol OUCombinedDelegate <OULoadDelegate, OUInteractionDelegate>
@end
// Same-selector redeclarations and diamonds must remain one callable member after flattening.
@protocol OULoadAgainDelegate <NSObject>
- (NSInteger)didLoad:(NSInteger)value withAdInfo:(NSInteger)info;
@end
@protocol OULoadDiamondDelegate <OULoadDelegate>
@end
@protocol OUDescendantDelegate <OUCombinedDelegate, OULoadAgainDelegate, OULoadDiamondDelegate>
@end
@interface OUAdCallbacks : NSObject <OUDescendantDelegate>
@property (nonatomic, readonly) NSInteger didRecordImpressionWithAdInfo;
+ (NSInteger)dispatchTo:(id<OUCombinedDelegate>)target;
@end
@interface OUClassInitialization : NSObject
@property (nonatomic, readonly) NSString *request;
- (instancetype)initWithRequest:(NSString *)request;
+ (void)initWithRequest:(NSString *)request completion:(void (^)(NSString *response))completion;
@end
@interface OUClassInitialization (Setup)
+ (NSInteger)initWithValue:(NSInteger)value;
@end

// Two valid native type spellings collapse to the same generated protocol interface.
@protocol OUMappedLoadDelegate <NSObject>
- (NSInteger)didLoad:(OUBadge *)value withInfo:(NSInteger)info;
@end
@protocol OUMappedRecordDelegate <NSObject>
- (NSInteger)didRecord:(id<OUBadge>)value withInfo:(NSInteger)info;
@end
@protocol OUMappedCombinedDelegate <OUMappedLoadDelegate, OUMappedRecordDelegate>
@end
@interface OUMappedCallbacks : NSObject <OUMappedCombinedDelegate>
@end

// A class-only parameterless init must not suppress the inherited instance constructor.
@protocol OUClassInitializationProtocol <NSObject>
+ (NSInteger)init;
@end
@interface OUClassOnlyInitialization : NSObject <OUClassInitializationProtocol>
+ (NSInteger)init;
@end

// MARK: - Shape 16 — declarations the headers mark unavailable (NS_UNAVAILABLE).
//
// An Objective-C consumer cannot use them, so neither may the binding: an unavailable selector has
// no implementation to answer it, and a framework's provisional API (a macro that expands to
// NS_UNAVAILABLE unless the app opts in) changes with the SDK. The initializer goes too, so the class
// has no default constructor. Dropping the middle enumerator must leave the next one its C value.
typedef NS_ENUM(NSInteger, OUStage) {
    OUStageDraft,
    OUStageProvisional NS_UNAVAILABLE,
    OUStageFinal,
};

@interface OUSealedToken : NSObject
- (instancetype)init NS_UNAVAILABLE;
+ (instancetype)new NS_UNAVAILABLE;
+ (instancetype)tokenWithValue:(NSInteger)value;
@property (nonatomic, readonly) NSInteger value;
- (NSInteger)provisionalValue NS_UNAVAILABLE;
- (OUStage)stageAfter:(OUStage)stage;
@end

NS_ASSUME_NONNULL_END
