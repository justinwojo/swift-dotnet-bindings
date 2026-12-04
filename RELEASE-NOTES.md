# SwiftBindings 11.1.0

This release lets Swift call your C# overrides, makes canceled async calls report what Swift actually did, and binds more of a typical library. Some generated names and types changed, so regenerate every binding with 11.1.0 and upgrade `SwiftBindings.Apple` to 27.2.1.

## Highlights

- **Swift calls your C# overrides** — if your C# class overrides a synchronous, non-throwing `open` method or property of a bound Swift class, Swift now calls your override when its signature only uses numbers, strings, classes from the same library, or optionals of those. A new `SB1004` warning flags overrides Swift won't call, and objects Swift returns now come back as their most-derived type, including your own subclass.
- **More of your library binds** — enum initializers, protocol-extension members, async members of generic classes, and members that use a typealias now bind, and completion handlers that report errors now get `…Async` overloads. Members whose C# names used to collide now get distinct names instead of failing to compile or being skipped.
- **Swift protocol values work in C#** — calling members on a Swift protocol value through its C# interface now works for child protocols, protocol compositions, and protocols with `static` or `init` requirements instead of throwing `NotSupportedException`. C# implementations of Swift `async` requirements no longer block a Swift thread, and their exceptions reach Swift as errors.
- **Fewer crashes and memory bugs** — this release fixes premature releases of Swift errors, double releases when `Dispose` races the finalizer, and Swift modifying the caller's copy of a struct argument. Members typed as an Objective-C protocol now take the platform interface (such as `IMTLTexture`) instead of an `object` that threw at runtime.

## Breaking changes

- **Regenerate every binding** — the 11.1 runtime throws an exception when it loads a binding built with 11.0, so rebuild your bindings with `SwiftBindings.Sdk` 11.1.0 and update any `SwiftBindings.Apple.*` framework packages (such as `SwiftBindings.Apple.StoreKit2`) to 27.2.1. Update any direct references to `SwiftBindings.Apple` or `SwiftBindings.Runtime` as well, since `SwiftBindings.Apple` 27.2.1 requires `SwiftBindings.Runtime` 11.1.0 or later.
- **Only `open` members are `virtual`** — overriding a Swift member that isn't `open` now fails with `CS0506`. Swift never called those overrides, so move that code into your own method and rebuild anything compiled against an 11.0 binding.
- **Some names changed** — to avoid collisions, a `static` protocol requirement that shares a name with an instance requirement is now `Static{Name}`, a subclass method that differs from an inherited method only by argument labels now includes them (`scale(times:)` → `ScaleTimes`), and overloads no longer reuse parameter names from other overloads. Some renames keep the old name as an `[Obsolete]` forwarder, so follow the compiler errors and warnings.
- **Some optional parameters are now required** — when two overloads have overlapping optional parameters, some of them are now required so that a call can't match both overloads. Pass the value explicitly where the compiler asks for it.
- **Actor-isolated properties are async** — a property isolated to an actor other than the main actor is now read with `Get{Name}Async()` and has no setter, and isolated subscripts are no longer bound. Await the new method, and use the type's methods to change its state.
- **Some types changed** — `Result<T, any Error>` callbacks and `[any Error]` now use `AnyError` instead of `ExistentialContainer1`, and `any Encodable`/`any Decodable` results use `ISwiftEncodable`/`ISwiftDecodable` instead of `object`. Completion handlers whose value is only valid during the callback no longer get an `…Async` overload, so use the callback form instead.

## Behaviour changes

- **Keep objects alive while Swift uses your overrides** — if your C# object is garbage-collected without being disposed and Swift then calls one of its overrides, the app terminates, so keep a reference or use `SwiftOverrides.KeepAliveUntilDisposed(obj)` and call `Dispose()` later. When calling `base` from an override, pass every argument, because a shorter overload calls back into your override.
- **Cancellation waits for Swift** — canceling a `CancellationToken` now asks Swift to cancel, and the `Task` reports what Swift actually did, so a purchase that completed is no longer reported as canceled. To stop waiting right away, use `task.WaitAsync(token)`.
- **Invalid enum values throw `ArgumentOutOfRangeException`** — passing a C# enum value that matches no Swift case now throws `ArgumentOutOfRangeException` instead of crashing the app. SwiftUI view sessions now throw `ArgumentOutOfRangeException` instead of `InvalidOperationException`.
- **`@MainActor` properties check the thread in Debug builds** — using one off the main thread throws `InvalidOperationException`, as `@MainActor` methods already do.

## Packages

| Package                  | Version |
|--------------------------|---------|
| SwiftBindings.Runtime    | 11.1.0  |
| SwiftBindings.Sdk        | 11.1.0  |
| SwiftBindings.Templates  | 11.1.0  |
| SwiftBindings.Apple      | 27.2.1  |

`SwiftBindings.Apple` 27.2.1 adds raw and DER bytes for CryptoKit's P-256, P-384, and P-521 ECDSA signatures. Its major and minor version numbers track the Xcode SDK it targets. See the [GitHub wiki](https://github.com/justinwojo/swift-dotnet-bindings/wiki) for installation and usage.
