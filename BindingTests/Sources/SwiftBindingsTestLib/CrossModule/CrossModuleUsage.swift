// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

import Foundation
import SwiftBindingsTestLibDependency

// MARK: - Cross-Module Type References

/// Uses DependencyPoint from the dependency module as parameter and return type.
/// Tests that the generator correctly resolves cross-module type references.
public func transformDependencyPoint(_ point: DependencyPoint, scale: Double) -> DependencyPoint {
    return DependencyPoint(x: point.x * scale, y: point.y * scale)
}

/// Uses DependencyConfig from the dependency module.
public func upgradeDependencyConfig(_ config: DependencyConfig) -> DependencyConfig {
    return DependencyConfig(name: config.name, version: config.version + 1)
}

/// Uses DependencyService class from the dependency module.
public func toggleDependencyService(_ service: DependencyService) -> String {
    service.isActive = !service.isActive
    return service.status()
}

/// Bridge API that takes a dependency Base type, dispatches one of ITS OWN methods
/// (`translated(dx:dy:)`, declared in SwiftBindingsTestLibDependency), and returns the dependency
/// Base type. This exercises the full cross-module round-trip the
/// topological dependency-finalize order protects: the dependency module's struct layout must be
/// finalized before this main-module member emits, or `point` would degrade to AnyType and the
/// foreign method call could not bind. Distinct from `transformDependencyPoint`, which only reads
/// the foreign struct's stored fields — this one calls through a foreign instance method.
public func shiftDependencyPoint(_ point: DependencyPoint, by delta: Double) -> DependencyPoint {
    return point.translated(dx: delta, dy: delta)
}

// MARK: - Cross-Module Protocol Conformance

/// A local struct that conforms to DependencyProtocol from the dependency module.
/// Tests that cross-module protocol conformances are correctly emitted.
public struct LocalConformant: DependencyProtocol {
    public var identifier: String
    public var tag: Int32

    public init(identifier: String, tag: Int32 = 0) {
        self.identifier = identifier
        self.tag = tag
    }

    public func describe() -> String {
        return "Local[\(tag)]: \(identifier)"
    }
}

/// Factory for creating LocalConformant instances.
public func makeLocalConformant(identifier: String, tag: Int32) -> LocalConformant {
    return LocalConformant(identifier: identifier, tag: tag)
}

/// Accepts any DependencyProtocol and returns its description.
/// Tests that the generated binding can pass local conformants to dependency protocol functions.
public func describeLocalConformant(_ conformant: some DependencyProtocol) -> String {
    return conformant.describe()
}

/// Accepts `any DependencyProtocol` as an EXISTENTIAL (not the `some`/opaque form
/// above). Forces the generated binding to box a cross-module conformer into a
/// Swift existential at the C#→Swift call site, which needs `LocalConformant`'s
/// `DependencyProtocol` conformance *descriptor* symbol to be present in its
/// `_protocolConformanceSymbols` map so `swift_getWitnessTable` can resolve the
/// witness table at box time. `DependencyProtocol` is cross-module (declared in
/// SwiftBindingsTestLibDependency) and has members, so the C# interface-stub gate
/// skips emitting `LocalConformant : IDependencyProtocol` — but the descriptor
/// dictionary gate must still emit the descriptor (the Failure A split between
/// `ShouldEmitConformanceInterface` and `ShouldEmitConformanceDictionary`).
/// Pre-fix the descriptor was dropped alongside the interface stub and boxing a
/// `LocalConformant` here failed at runtime.
public func describeAnyDependency(_ dep: any DependencyProtocol) -> String {
    return dep.describe()
}

// MARK: - Cross-Module Property Type (Part B-1)

/// Struct with a cross-module type as a stored property.
/// Tests that cross-module type references work in property positions.
public struct AnnotatedLocation {
    public var label: String
    public var point: DependencyPoint

    public init(label: String, point: DependencyPoint) {
        self.label = label
        self.point = point
    }

    public func summary() -> String {
        return "\(label): (\(point.x), \(point.y))"
    }
}

/// Factory for AnnotatedLocation.
public func makeAnnotatedLocation(label: String, x: Double, y: Double) -> AnnotatedLocation {
    return AnnotatedLocation(label: label, point: DependencyPoint(x: x, y: y))
}

/// Reads the point from an AnnotatedLocation (tests property getter round-trip).
public func getLocationPoint(_ location: AnnotatedLocation) -> DependencyPoint {
    return location.point
}

// MARK: - Cross-Module Collection (Part B-2)

/// Takes an array of DependencyPoints and returns the sum point.
/// Tests cross-module types in collection parameters and returns.
public func sumDependencyPoints(_ points: [DependencyPoint]) -> DependencyPoint {
    var totalX = 0.0
    var totalY = 0.0
    for p in points {
        totalX += p.x
        totalY += p.y
    }
    return DependencyPoint(x: totalX, y: totalY)
}

/// Returns an array of DependencyPoints (tests collection return with cross-module element).
public func makeDependencyPointGrid(rows: Int32, cols: Int32) -> [DependencyPoint] {
    var result: [DependencyPoint] = []
    for r in 0..<rows {
        for c in 0..<cols {
            result.append(DependencyPoint(x: Double(c), y: Double(r)))
        }
    }
    return result
}

// MARK: - Cross-Module Enum Usage (Part B-3)

/// Uses DependencyStatus enum from the dependency module as parameter and return.
public func promoteDependencyStatus(_ status: DependencyStatus) -> DependencyStatus {
    switch status {
    case .unknown: return .pending
    case .pending: return .active
    case .active: return .active  // already at max
    case .inactive: return .pending
    @unknown default: return .unknown
    }
}

/// Returns the label for a DependencyStatus (tests enum property access cross-module).
public func describeDependencyStatus(_ status: DependencyStatus) -> String {
    return "Status: \(status.label)"
}

// MARK: - Cross-Module Closure (Part B-4)

/// Takes a closure that receives a DependencyPoint.
/// Tests cross-module types as closure parameters.
public func applyToDependencyPoint(x: Double, y: Double, action: (DependencyPoint) -> Void) {
    let point = DependencyPoint(x: x, y: y)
    action(point)
}

/// Takes a closure that transforms a DependencyPoint and returns the result.
public func mapDependencyPoint(_ point: DependencyPoint, transform: (DependencyPoint) -> DependencyPoint) -> DependencyPoint {
    return transform(point)
}

// MARK: - Cross-Module Extension (Part B-5)

/// Extension on DependencyPoint defined in the main library.
/// Tests cross-module protocol extension pattern.
extension DependencyPoint {
    /// Scales both coordinates by the given factor.
    public func scaled(by factor: Double) -> DependencyPoint {
        return DependencyPoint(x: self.x * factor, y: self.y * factor)
    }

    /// Returns the Manhattan distance from origin.
    public var manhattanDistance: Double {
        return abs(x) + abs(y)
    }

    /// Cross-module struct-extension method taking and returning a SimpleEnum
    /// (`DependencyStatus`). Locks in the @_cdecl SimpleEnum lowering on the
    /// struct-receiver trampoline path: the C# side casts (int)status across
    /// the boundary, the Swift trampoline reconstructs the enum via
    /// `DependencyStatus(rawValue:)!` for the call and surfaces `.rawValue` on
    /// the return.
    public func classify(against status: DependencyStatus) -> DependencyStatus {
        switch status {
        case .unknown: return x > 0 ? .pending : .unknown
        case .pending: return .active
        case .active: return .active
        case .inactive: return .pending
        @unknown default: return .unknown
        }
    }

    /// Synthetic-name collision: a user parameter named `self_` on a struct-receiver
    /// extension method that returns a frozen struct (indirect `__resultPtr` result). The
    /// trampoline injects both `self_` (receiver pointer) and `__resultPtr`; without the
    /// binding escape, `self_` would duplicate the receiver parameter and the wrapper would
    /// be silently dropped.
    public func offset(self_: Double) -> DependencyPoint {
        return DependencyPoint(x: self.x + self_, y: self.y + self_)
    }

    /// Bug (e) sub-case e-1: two UNLABELED parameters on a cross-module struct-extension
    /// method (a date library's `arg0:` symptom — extending a Foundation type with unlabeled
    /// params, reproduced here on the cross-module `DependencyPoint`). Pre-fix, the
    /// struct-receiver trampoline reconstructed the Swift call-site label straight from
    /// `ArgumentDecl.Name`, checking only for a literal `"_"` sentinel; an unlabeled
    /// parameter's *parsed* name can instead be an auto-generated placeholder (e.g.
    /// `"arg0"`), which that check didn't recognize — emitting a spurious external label
    /// (`arg0: value`) the original declaration never had, which swiftc rejects at the
    /// trampoline's internal call site. The fix routes label reconstruction through the
    /// canonical `CdeclParamMapper.BuildSwiftCallArgLabel`.
    public func offsetBy(_ dx: Double, _ dy: Double) -> DependencyPoint {
        return DependencyPoint(x: self.x + dx, y: self.y + dy)
    }

    /// Generated-local collision on the struct-receiver extension's return marshalling.
    /// A class return is read back through a local the emitter declares straight into the
    /// body that already holds this method's parameters — and this parameter is spelled
    /// exactly that way. The returned value folds the receiver and the parameter together,
    /// so a body that read the wrong identifier would change the answer rather than merely
    /// fail to compile.
    public func tokenScaled(result: Double) -> DependencyToken {
        return DependencyToken(value: Int32(self.x * 10 + result))
    }

    /// `self` is a legal Swift argument label, so a member can project a parameter spelled
    /// exactly like the receiver the extension method declares. On a struct receiver the two
    /// land in the same C# parameter list. The returned point folds the receiver and the
    /// parameter together with different signs, so a body that read the wrong identifier
    /// would change the answer rather than merely fail to compile.
    public func offsetWithSelfLabel(self: Double) -> DependencyPoint {
        return DependencyPoint(x: x + self, y: y - self)
    }
}

/// A protocol with an EXTENSION-DEFAULT computed property (no per-conformer override).
/// `DependencyPoint` below conforms via an empty `extension DependencyPoint:
/// DependencyMagnitudeProviding {}`, so reading `.magnitudeLabel` on a `DependencyPoint`
/// resolves entirely through this protocol extension's default implementation.
public protocol DependencyMagnitudeProviding {
    var magnitudeLabel: String { get }
}

extension DependencyMagnitudeProviding {
    public var magnitudeLabel: String {
        return "magnitude"
    }
}

/// Bug (e) sub-case e-2: a cross-module struct conforms to a protocol purely through
/// its extension-default property, with no override (a date library's `.calendar`/`.year`
/// "invoked as a function" symptom). `ProtocolExtensionEmitter` synthesizes a getter
/// MethodDecl for the extension-default property and marks it
/// `IsExtensionPropertyGetter`; pre-fix, the cross-module struct trampoline always
/// emitted a call expression (`__self.magnitudeLabel(...)`) regardless of that flag, so
/// a property getter was invoked with parens and swiftc rejected it ("cannot call
/// value of non-function type"). The fix reads the property (`__self.magnitudeLabel`,
/// no parens) when the flag is set.
extension DependencyPoint: DependencyMagnitudeProviding {}

/// Free function that uses the extension method.
public func scaleDependencyPoint(_ point: DependencyPoint, factor: Double) -> DependencyPoint {
    return point.scaled(by: factor)
}

/// Lightweight pure-Swift class used as the success-path payload of the
/// `produceToken` completion below. Reproduces the
/// `(Token?, (any Error)?) -> Void` Optional<class> closure-arg shape.
public class DependencyToken {
    public let value: Int32
    public init(value: Int32) { self.value = value }
}

// MARK: - Cross-Module Class Extension

/// Extension on `DependencyService` (a class declared in the dependency
/// module). Reproduces the pattern where module B layers extra API onto a class
/// owned by module A. Class receivers route through `CrossModuleExtensionEmitter`
/// so the extension members surface as
/// `static partial class DependencyServiceSwiftBindingsTestLibExtensions`.
extension DependencyService {
    /// Returns the receiver's tag-shifted activation flag. Pure-Swift class
    /// receiver, primitive parameter and primitive return — exercises a
    /// CallConvSwift call site that routes the receiver through SwiftSelf and
    /// a primitive arg through the regular register.
    public func taggedActivation(tag: Int32) -> Int32 {
        return self.isActive ? tag : -tag
    }

    /// Activates the receiver and returns whether the receiver is now active.
    /// Tests instance-mutating extension dispatch on class receivers without
    /// crossing the Swift-String register-vs-indirect-result boundary.
    public func activateAndReport() -> Bool {
        self.isActive = true
        return self.isActive
    }

    /// Synthetic-name collision: a user parameter named `self_` on a class-receiver
    /// extension method. The class trampoline injects `self_` for the receiver pointer;
    /// without the binding escape the wrapper would declare `self_` twice and be silently
    /// dropped.
    public func tagWithSelf(self_: Int32) -> Int32 {
        return self.isActive ? self_ : -self_
    }

    /// Synthetic-name collision on the async/throws trampoline, which injects
    /// `completionFn`/`completionCtx`/`self_`. The user parameter `self_` collides with
    /// the injected receiver pointer.
    public func computeAsyncWithSelf(self_: Int32) async -> Int32 {
        return self.isActive ? self_ * 2 : -self_
    }

    /// Closure-bearing cross-module class extension on a pure-Swift class receiver.
    /// The completion block fires synchronously inside the trampoline so a per-call
    /// GCHandle lifetime is sufficient.
    public func computeWithCompletion(value: Int32, completion: @escaping (Int32) -> Void) {
        completion(self.isActive ? value * 2 : -value)
    }

    /// Cross-module class-extension plain-throws probe. The success arm proves the
    /// TaskCompletionSource trampoline actually completes; the positive arm throws a
    /// registered current-module class error carrying a tracked payload; the negative arm
    /// throws Foundation.NSError, which is intentionally outside this module's registry.
    public func reviewedThrow(mode: Int32) throws -> Int32 {
        if mode == 0 { return 73 }
        if mode > 0 { throw SyncCascadeTrackedClassError(code: mode) }
        throw NSError(
            domain: "SwiftBindingsTestLib.CrossModuleExtensionUnregistered",
            code: 9901,
            userInfo: [NSLocalizedDescriptionKey: "cross-module-extension-unregistered-9901"])
    }

    /// Synthetic-name collision on the SYNC closure trampoline (`EmitSwiftClosureTrampoline`).
    /// The trampoline injects `self_` for the receiver pointer, so a user parameter of the same
    /// name must escape the injected binding or the wrapper declares `self_` twice and is
    /// silently dropped. `tagWithSelf` next door is the no-closure sibling of the same shape:
    /// both now reach the trampoline, so the escape has to hold for a plain primitive method
    /// and not only for a closure-bearing one. The completion fires synchronously here, so a
    /// per-call GCHandle is sufficient.
    public func reportWithSelf(self_: Int32, completion: @escaping (Int32) -> Void) {
        completion(self.isActive ? self_ : -self_)
    }

    /// Completion block exercising Optional&lt;class&gt; + Optional&lt;any Error&gt;
    /// closure args end-to-end. When `activate` is true the receiver hands back
    /// a `DependencyToken` and a nil error; otherwise it hands back a nil token
    /// and an `NSError` so both nil legs of the optional bridge are covered.
    public func produceToken(activate: Bool, completion: @escaping (DependencyToken?, (any Error)?) -> Void) {
        if activate {
            completion(DependencyToken(value: 42), nil)
        } else {
            completion(nil, NSError(domain: "DependencyService", code: 2, userInfo: [NSLocalizedDescriptionKey: "inactive"]))
        }
    }

    /// Async-throws cross-module class extension — reproduces the
    /// `APIClient.createToken(withCard:) async throws -> Token` shape.
    /// Throws when the receiver is inactive so the failure path is exercised
    /// alongside the happy path.
    public func computeAsync(value: Int32) async throws -> Int32 {
        if !self.isActive {
            throw NSError(domain: "DependencyService", code: 1, userInfo: [NSLocalizedDescriptionKey: "inactive"])
        }
        return value * 3
    }

    /// Cancellation-aware async-throws extension member. `Task.sleep` throws
    /// `CancellationError` when the launched Swift Task is cancelled, so a C#
    /// CancellationToken cancel must surface as a *canceled* (not faulted)
    /// Task well before the deliberately long deadline elapses. Uncancelled
    /// calls with a short deadline complete normally with the echoed value.
    public func computeAfterDelay(value: Int32, nanoseconds: Int64) async throws -> Int32 {
        try await Task.sleep(nanoseconds: UInt64(nanoseconds))
        return value
    }

    /// Static class func on a class receiver with a primitive arg and primitive return.
    public class func makeWithSeed(_ seed: Int32) -> DependencyService {
        return DependencyService(name: "seed-\(seed)", isActive: seed > 0)
    }

    /// Static class func taking a Swift.String — locks the static, String-param, class-return
    /// shape. Routes through the wrapper-library trampoline because the simple
    /// direct-CallConvSwift path cannot synthesize the Swift.String two-word value layout.
    public class func makeWithLabel(_ label: String) -> DependencyService {
        return DependencyService(name: label, isActive: true)
    }

    /// Closure-bearing instance method with a Swift.String parameter: receiver,
    /// String arg, and escaping completion closure co-occur. Routes through the
    /// trampoline because of the String + closure pair.
    public func notifyLabel(_ label: String, completion: @escaping (Int32) -> Void) {
        completion(Int32(label.count) + (self.isActive ? 1 : 0))
    }

    /// Generated-local collision on the class-receiver extension's return marshalling.
    /// Same shape as `DependencyPoint.tokenScaled(result:)` but on the class path, which
    /// is a different emitter: a class return is read back through a local declared into
    /// the body that already holds this method's parameters.
    public func tokenTagged(result: Int32) -> DependencyToken {
        return DependencyToken(value: self.isActive ? result : -result)
    }

    /// Same `self`-argument-label shape as `DependencyPoint.offsetWithSelfLabel(self:)` but on
    /// the class receiver, which is a different emitter. The result folds the receiver's own
    /// state and the parameter together, so reading the wrong identifier changes the answer.
    public func tagWithSelfLabel(self: Int32) -> Int32 {
        return isActive ? self * 3 : -self
    }

    /// A resilient (non-`@frozen`) struct return on a class receiver. Swift cannot hand this
    /// back in registers — the caller does not know the layout — so it writes it into a
    /// caller-supplied buffer, which the call site sizes from the type's metadata. Those three
    /// generated locals share the body with this member's parameters, and each parameter here
    /// is spelled exactly like one of them; all three are folded into the returned version with
    /// distinct weights so a body that read the wrong identifier changes the value.
    public func configTagged(metadata: Int32, buffer: Int32, indirectResult: Int32) -> DependencyConfig {
        return DependencyConfig(
            name: isActive ? "tagged-active" : "tagged-inactive",
            version: metadata * 100 + buffer * 10 + indirectResult)
    }
}

// NOTE: Module name = type name collision is tested through validation libraries.
// Swift issue #56573 prevents including this pattern in a library-evolution-enabled
// module used as a build dependency.

// MARK: - Cross-Module Nested-Type Rename Propagation

/// Returns the alert-type case from a dependency-owned `DependencyContainer`.
/// Locks the producer-side nested-type rename (`AlertType` -> `AlertTypeKind`):
/// the consumer must reference the renamed C# name when emitting this
/// function's return type and `Container_AlertType_Get` thunk signature.
public func getDependencyContainerAlertType(_ container: DependencyContainer) -> DependencyContainer.AlertType {
    return container.alertType
}

/// Builds a `DependencyContainer` with the supplied alert type. Locks the
/// renamed C# name on the parameter side as well.
public func makeDependencyContainer(name: String, alert: DependencyContainer.AlertType) -> DependencyContainer {
    return DependencyContainer(name: name, alertType: alert)
}

/// Holds a renamed cross-module nested type as a property. The consumer-emitted
/// property type must use `DependencyContainer.AlertTypeKind`, otherwise the
/// generated C# fails to compile with CS0426.
public struct DependencyContainerHolder {
    public let label: String
    public let alert: DependencyContainer.AlertType

    public init(label: String, alert: DependencyContainer.AlertType) {
        self.label = label
        self.alert = alert
    }

    public func summarize() -> String {
        return "\(label):\(alert.rawValue)"
    }
}

/// Factory for `DependencyContainerHolder`.
public func makeDependencyContainerHolder(label: String, alert: DependencyContainer.AlertType) -> DependencyContainerHolder {
    return DependencyContainerHolder(label: label, alert: alert)
}

/// Takes the dependency's enum with a floored case: the bound module refuses the case in managed
/// code, from the dependency's own availability.
public func dependencyFlooredModeRawValue(_ mode: DependencyFlooredMode) -> Int32 {
    return mode.rawValue
}

/// The dependency's floored enum inside an array.
public func dependencyFlooredModeArraySum(_ modes: [DependencyFlooredMode]) -> Int32 {
    return modes.reduce(0) { $0 + $1.rawValue }
}
