// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#import "ObjCUmbrella.h"
// Shape 10's read-write category property needs associated-object storage: an ObjC category
// cannot add an ivar.
#import <objc/runtime.h>

// Shape 2 — the genuinely-exported C function (the inline sibling is header-only).
int32_t OUExportedTriple(int32_t x) { return x * 3; }

// Shape 16 — call back through a pointer to a function-TYPE typedef.
int32_t OUApplyBinaryOp(OUBinaryOp *op, int32_t lhs, int32_t rhs) { return op(lhs, rhs); }
int32_t OUApplyOpTable(OUOpTable table, int32_t lhs, int32_t rhs) { return table.op(lhs, rhs) + table.bias; }

// Shape 17 — record pointers crossing as addresses.
struct OUTally { int32_t value; };

OUTally *OUTallyCreate(int32_t start) {
    OUTally *tally = malloc(sizeof(OUTally));
    tally->value = start;
    return tally;
}
int32_t OUTallyIncrement(OUTally *tally) { return ++tally->value; }
void OUTallyDestroy(struct OUTally *tally) { free(tally); }

OUNodeList *OUNodeListCreate(int32_t count) {
    OUNodeList *list = malloc(sizeof(OUNodeList));
    list->nodes = calloc((size_t)count, sizeof(OUNode));
    list->count = count;
    for (int32_t i = 0; i < count; i++) {
        list->nodes[i].value = (i + 1) * 10;
        list->nodes[i].owner = list;
    }
    return list;
}
int32_t OUNodeListSum(const OUNodeList *list) {
    int32_t sum = 0;
    for (int32_t i = 0; i < list->count; i++) sum += list->nodes[i].value;
    return sum;
}
int32_t OUNodeListOwnerIsList(const OUNodeList *list) {
    for (int32_t i = 0; i < list->count; i++)
        if (list->nodes[i].owner != list) return 0;
    return 1;
}
void OUNodeListDestroy(OUNodeList *list) {
    free(list->nodes);
    free(list);
}

FILE *OUOpenNullStream(void) { return fopen("/dev/null", "w"); }
int32_t OUCloseStream(FILE *stream) { return (int32_t)fclose(stream); }

uint32_t OUMatrixCell(const OUMatrix *matrix, int32_t row, int32_t column) { return matrix->cells[row][column]; }

static int32_t OUSubtract(int32_t lhs, int32_t rhs) { return lhs - rhs; }
int32_t (*OUGetSubtractOp(void))(int32_t lhs, int32_t rhs) { return OUSubtract; }

// Shape 18 — value pointers in a field, a return and a block parameter.
static int32_t OULabeledSlotStorage;

OULabeledSlot OULabeledSlotMake(int32_t initial) {
    OULabeledSlotStorage = initial;
    return (OULabeledSlot){ .label = "tally", .slot = &OULabeledSlotStorage };
}
int32_t OULabeledSlotBump(OULabeledSlot slot) { return ++*slot.slot; }
const char *OUFixtureLabel(void) { return "ou.fixture"; }

@implementation OUValueWalker
- (int32_t)walkUpTo:(int32_t)count visitor:(void (^)(int32_t value, BOOL *stop))visitor {
    int32_t visited = 0;
    BOOL stop = NO;
    for (int32_t i = 0; i < count && !stop; i++) {
        visitor(i, &stop);
        visited++;
    }
    return visited;
}
@end

// Shape 13 — the constant definitions that give each `extern` declaration a real exported
// symbol. Values are deliberately unrelated to the symbol names so a null read cannot pass.
NSString * const OUDefaultChannelName = @"ou.channel.default";
OUEventName const OUEventNameLaunch = @"ou.event.launch";
NSInteger const OUMaxRetryCount = 7;
long const OUNativeWidthTicks = 4096;
int64_t const OUFixedWidthTicks = 8192;
double const OUScaleFactor = 2.5;
CGSize const OUDefaultTileSize = { 256, 512 };

// Shape 1 — the single `tally` implementation backing both the property and the method.
@implementation OUCounter
- (NSInteger)tally { return 7; }
@end

// Shape 3 — a concrete protocol conformer + a container returning a protocol-typed array.
@implementation OUElementBox {
    NSString *_name;
}
- (instancetype)initWithName:(NSString *)name {
    if ((self = [super init])) { _name = [name copy]; }
    return self;
}
- (NSString *)describeElement { return [NSString stringWithFormat:@"element:%@", _name]; }
@end

@implementation OUContainer
- (NSArray<id<OUElement>> *)makeElements {
    return @[[[OUElementBox alloc] initWithName:@"alpha"],
             [[OUElementBox alloc] initWithName:@"beta"]];
}
@end

// Shape 4 — fire the optional callback only when the listener implements it.
@implementation OUNotifier
- (void)emit:(NSInteger)value {
    if ([self.listener respondsToSelector:@selector(didReceiveValue:)]) {
        [self.listener didReceiveValue:value];
    }
}
@end

// Shape 5 — the ML-1 collision fixture types.
@implementation OUCamera {
    NSInteger _altitude;
}
- (instancetype)initWithAltitude:(NSInteger)altitude {
    if ((self = [super init])) { _altitude = altitude; }
    return self;
}
- (NSInteger)altitude { return _altitude; }
@end

@implementation OUMapView
- (OUCamera *)camera:(NSInteger)bounds fittingX:(NSInteger)x edgePadding:(NSInteger)padding {
    return [[OUCamera alloc] initWithAltitude:bounds + x + padding];
}
@end

// Shape 6 — invoke the protocol-returning factory block and round-trip the element's text.
@implementation OUFactoryHost
- (NSString *)runFactory:(OUElementFactory)factory {
    id<OUElement> element = factory(3);
    return [element describeElement];
}
@end

// Shape 7 — return known values of each formerly-unresolvable Apple system type.
@implementation OUSystemTypes
- (NSOperatingSystemVersion)minimumVersion {
    NSOperatingSystemVersion v;
    v.majorVersion = 15;
    v.minorVersion = 2;
    v.patchVersion = 0;
    return v;
}
- (BOOL)acceptsReadingOptions:(NSDataReadingOptions)options {
    return (options & NSDataReadingMappedIfSafe) != 0;
}
- (NSURLSessionTaskState)currentTaskState { return NSURLSessionTaskStateSuspended; }
- (UIApplicationState)preferredApplicationState { return UIApplicationStateBackground; }
- (NSJSONReadingOptions)defaultReadingOptions { return NSJSONReadingMutableContainers; }
- (NSJSONWritingOptions)defaultWritingOptions { return NSJSONWritingPrettyPrinted; }
@end

// Shape 8a — the class half of the class/protocol name clash.
@implementation OUBadge {
    NSString *_label;
}
- (instancetype)initWithLabel:(NSString *)label {
    if ((self = [super init])) { _label = [label copy]; }
    return self;
}
- (NSString *)badgeLabel { return [NSString stringWithFormat:@"badge:%@", _label]; }
+ (BOOL)acceptsBadge:(id<OUBadge>)candidate {
    return [candidate conformsToProtocol:@protocol(OUBadge)];
}
@end

// Shape 8b — the acronym-renamed class; both `instancetype` returners hand back a real instance.
@implementation NSURLBadgeBox
+ (instancetype)defaultBox {
    NSURLBadgeBox *box = [[NSURLBadgeBox alloc] init];
    box.tag = @"default";
    return box;
}
- (instancetype)reboxWithTag:(NSString *)tag {
    NSURLBadgeBox *box = [[NSURLBadgeBox alloc] init];
    box.tag = [NSString stringWithFormat:@"%@+%@", self.tag, tag];
    return box;
}
@end

// Shape 8c — fire the renamed observer protocol's optional callback when it is implemented.
@implementation NSURLBadgeEmitter
- (void)changeBadge:(NSString *)tag {
    if ([self.delegate respondsToSelector:@selector(badgeDidChange:)]) {
        [self.delegate badgeDidChange:tag];
    }
}
- (BOOL)delegateConformsToObserverProtocol {
    return [self.delegate conformsToProtocol:@protocol(NSURLBadgeObserver)];
}
@end

// Shape 9a — build and read back the typedef-spelled Foundation range struct.
@implementation OURangeSugarTypes
- (NSRange)rangeWithLocation:(NSUInteger)location length:(NSUInteger)length {
    return NSMakeRange(location, length);
}
- (NSUInteger)endOfRange:(NSRange)range { return NSMaxRange(range); }
- (NSUInteger)combinedLengthOfRange:(NSRange)first andRange:(NSRange)second {
    return first.length + second.length;
}
@end

// Shape 9b — return and consume enums the platform assembly already declares.
@implementation OUSystemEnumTypes
- (NSComparisonResult)compareLength:(NSUInteger)length toLength:(NSUInteger)other {
    if (length < other) return NSOrderedAscending;
    if (length > other) return NSOrderedDescending;
    return NSOrderedSame;
}
- (UIUserInterfaceStyle)preferredInterfaceStyle { return UIUserInterfaceStyleDark; }
- (BOOL)acceptsInterfaceStyle:(UIUserInterfaceStyle)style {
    return style == UIUserInterfaceStyleDark;
}
@end

// Shape 10 — the boxing half is a class method, the unboxing half instance properties.
@implementation NSValue (OUBoxing)
+ (NSValue *)ou_valueWithSpan:(double)span {
    return [NSValue valueWithBytes:&span objCType:@encode(double)];
}
+ (NSValue *)ou_valueWithSpans:(const double *)spans count:(NSUInteger)count {
    // Sums the run so a caller can tell "every element arrived" from "the first one did" — and a
    // zeroed buffer (what an `out` projection would deliver) from a real one.
    double total = 0;
    for (NSUInteger i = 0; i < count; i++) {
        total += spans[i];
    }
    return [NSValue valueWithBytes:&total objCType:@encode(double)];
}
- (double)ou_spanValue {
    double span = 0;
    if (strcmp(self.objCType, @encode(double)) == 0) {
        [self getValue:&span size:sizeof(span)];
    }
    return span;
}
- (NSInteger)ou_spanRank {
    NSNumber *rank = objc_getAssociatedObject(self, @selector(ou_spanRank));
    return rank.integerValue;
}
- (void)setOu_spanRank:(NSInteger)rank {
    objc_setAssociatedObject(self, @selector(ou_spanRank), @(rank), OBJC_ASSOCIATION_RETAIN_NONATOMIC);
}
@end

// Shape 11 — the base owns the wide `title`; the subclass owns the widened `rank`.
@implementation OUShape
- (NSInteger)rank { return 1; }
@end

@implementation OUPolyShape
// `title` is the superclass's member — the subclass declaration only restates the conformance.
@dynamic title;
@synthesize rank = _rank;
@end

// The conformance-only subclass inherits `title` wholesale; nothing to declare.
@implementation OUQuietPolyShape
@end

// Shape 12 — the element-pointer + `count:` array shapes. Every method reads or writes `count`
// elements through the pointer, so a binding that projected the pointer as a single `out` value
// would be observably wrong here (zeroed input, one-slot output) without failing to compile.
@implementation OUPointBuffer {
    NSMutableData *_points;
}

- (instancetype)init {
    if ((self = [super init])) { _points = [NSMutableData data]; }
    return self;
}

- (NSInteger)storedCount { return (NSInteger)(_points.length / sizeof(CGPoint)); }

+ (instancetype)bufferWithPoints:(const CGPoint *)points count:(NSUInteger)count {
    OUPointBuffer *buffer = [[OUPointBuffer alloc] init];
    [buffer->_points appendBytes:points length:count * sizeof(CGPoint)];
    return buffer;
}

- (void)appendPoints:(const CGPoint *)points count:(NSUInteger)count scaledBy:(CGFloat)scale {
    for (NSUInteger i = 0; i < count; i++) {
        CGPoint scaled = CGPointMake(points[i].x * scale, points[i].y * scale);
        [_points appendBytes:&scaled length:sizeof(CGPoint)];
    }
}

- (void)copyPointsInto:(CGPoint *)points count:(NSUInteger)count {
    const CGPoint *stored = (const CGPoint *)_points.bytes;
    NSUInteger available = _points.length / sizeof(CGPoint);
    NSUInteger copyCount = count < available ? count : available;
    for (NSUInteger i = 0; i < copyCount; i++) points[i] = stored[i];
}

- (CGFloat)distanceFromOrigin:(const CGPoint *)point {
    return (CGFloat)sqrt((double)(point->x * point->x + point->y * point->y));
}

- (BOOL)tryFirstPoint:(CGPoint *)outPoint {
    if (_points.length < sizeof(CGPoint)) return NO;
    *outPoint = *((const CGPoint *)_points.bytes);
    return YES;
}

- (CGFloat)sumOfX {
    const CGPoint *stored = (const CGPoint *)_points.bytes;
    NSUInteger count = _points.length / sizeof(CGPoint);
    CGFloat sum = 0;
    for (NSUInteger i = 0; i < count; i++) sum += stored[i].x;
    return sum;
}

@end

// Shape 14 — the module-tag-prefixed enum.
@implementation OUSourcePicker
- (OUSourceKind)nextAfter:(OUSourceKind)kind {
    return kind == OUMapgrid ? OUMapRaster : (OUSourceKind)(kind + 1);
}
@end

// Shape 15 — the delegate whose first selector segment carries semantics.
@implementation OUChartView
- (void)failWithReason:(NSString *)reason {
    if ([self.delegate respondsToSelector:@selector(chartViewDidFailRenderingChart:withReason:)]) {
        [self.delegate chartViewDidFailRenderingChart:self withReason:reason];
    }
}
- (void)selectIndex:(NSInteger)index {
    if ([self.delegate respondsToSelector:@selector(chartView:didSelectIndex:)]) {
        [self.delegate chartView:self didSelectIndex:index];
    }
}
@end

// Native deallocation counts distinguish a leaked owned return from managed value equality.
static int OUOwnershipDeallocations;
@implementation OUOwnershipToken
- (int)answer { return 42; }
- (void)dealloc { OUOwnershipDeallocations++; }
@end
@implementation OUOwnershipOracle
+ (OUOwnershipToken *)ownedFactory { return [OUOwnershipToken new]; }
+ (OUOwnershipToken *)newToken { return [OUOwnershipToken new]; }
+ (OUOwnershipToken *)familyFactory { return [OUOwnershipToken new]; }
+ (OUOwnershipToken *)borrowedFactory { return [OUOwnershipToken new]; }
+ (OUOwnershipToken *)newBorrowed { return [OUOwnershipToken new]; }
+ (OUOwnershipToken *)newProperty { return [OUOwnershipToken new]; }
+ (void)consume:(OUOwnershipToken * __attribute__((ns_consumed)))value { (void)value; }
+ (int)inspect:(OUOwnershipToken *)value { return [value answer]; }
+ (int)deallocCount { return OUOwnershipDeallocations; }
+ (void)increment:(inout int *)value { *value += 1; }
+ (void)incrementMacro:(OU_INPUT_OUTPUT int *)value { *value += 1; }
+ (int)readValue:(in int *)value { return *value; }
+ (void)writeValue:(out int *)value { *value = 42; }
@end

@implementation OUAdCallbacks
- (NSInteger)didRecordImpressionWithAdInfo { return 99; }
- (NSInteger)didLoad:(NSInteger)value withAdInfo:(NSInteger)info { return value + info; }
- (NSInteger)didRecordImpression:(NSInteger)value withAdInfo:(NSInteger)info { return value * info; }
+ (NSInteger)dispatchTo:(id<OUCombinedDelegate>)target {
    return [target didLoad:3 withAdInfo:4] + [target didRecordImpression:5 withAdInfo:6];
}
@end
@implementation OUClassInitialization
- (instancetype)initWithRequest:(NSString *)request {
    if ((self = [super init])) { _request = [request copy]; }
    return self;
}
+ (void)initWithRequest:(NSString *)request completion:(void (^)(NSString *response))completion {
    completion([@"class:" stringByAppendingString:request]);
}
@end
@implementation OUClassInitialization (Setup)
+ (NSInteger)initWithValue:(NSInteger)value { return value + 10; }
@end

@implementation OUMappedCallbacks
- (NSInteger)didLoad:(OUBadge *)value withInfo:(NSInteger)info { return [value badgeLabel].length + info; }
- (NSInteger)didRecord:(id<OUBadge>)value withInfo:(NSInteger)info { return [value badgeLabel].length * info; }
@end

@implementation OUClassOnlyInitialization
+ (NSInteger)init { return 123; }
@end

// Shape 16 — the initializer is unavailable to consumers; the factory uses a private one.
@interface OUSealedToken ()
- (instancetype)initWithSealedValue:(NSInteger)value;
@end
@implementation OUSealedToken
- (instancetype)initWithSealedValue:(NSInteger)value {
    if ((self = [super init])) { _value = value; }
    return self;
}
+ (instancetype)tokenWithValue:(NSInteger)value { return [[self alloc] initWithSealedValue:value]; }
- (OUStage)stageAfter:(OUStage)stage { return stage == OUStageDraft ? OUStageFinal : OUStageDraft; }
@end
