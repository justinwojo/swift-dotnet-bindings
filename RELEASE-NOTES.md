# SwiftBindings 11.1.2

This release fixes how the SDK handles static dependencies, addressing cases where an app could end up with two copies of the same native library. Only `SwiftBindings.Sdk` changed (`SwiftBindings.Runtime` and `SwiftBindings.Templates` are republished at 11.1.2 unchanged). Update `SwiftBindings.Sdk` to 11.1.2 in your binding project and rebuild.

## Highlights

- **Static dependencies no longer require a separate NuGet package** — a static `<SwiftFrameworkDependency>` is linked into your binding's native wrapper, so your package already ships it and `dotnet pack` now requires `PackageId` and `PackageVersion` (SWIFTBIND040) only for dynamic dependencies. Previously, referencing another package to satisfy SWIFTBIND040 put a second copy of the library in the app, causing duplicate Objective-C classes and separate static state.
- **Warning for duplicate static dependencies** — the SDK now emits warning SWIFTBIND147 when a static dependency is also shipped by another reference, such as an Objective-C binding package for the same library.

## Behaviour changes

- **`ProjectReference` to a non-SwiftBindings project** — dynamic xcframeworks in the referenced project's directory are now linked into the binding's native wrapper, so the build no longer fails at link time. A static xcframework now fails the build with SWIFTBIND146, which shows the `<SwiftFrameworkDependency>` item to declare instead.
- **`IsBindingProject=true` in a Swift binding** — the build now fails with SWIFTBIND006 and names the property, replacing the Objective-C "No API definition file specified" error.

## Other fixes

- **SWIFTBIND081 matches by package ID** — it now reads the referenced project's `PackageId` property instead of its file name, so it no longer falsely reports a missing reference.

## Reported issues fixed

- **[#51](https://github.com/justinwojo/swift-dotnet-bindings/issues/51) — Packing a binding with static dependencies** — packing a Swift binding for static libraries also shipped by an Objective-C binding package failed with SWIFTBIND040, and the suggested fix would have linked the libraries twice. These bindings now pack using `<SwiftFrameworkDependency>` items without `PackageId` or `PackageVersion`.

## Packages

| Package                  | Version |
|--------------------------|---------|
| SwiftBindings.Runtime    | 11.1.2  |
| SwiftBindings.Sdk        | 11.1.2  |
| SwiftBindings.Templates  | 11.1.2  |

`SwiftBindings.Apple` stays at 27.2.1. See the [GitHub wiki](https://github.com/justinwojo/swift-dotnet-bindings/wiki) for installation and usage.
