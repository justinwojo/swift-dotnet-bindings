# SwiftBindings 11.1.3

This release fixes a SWIFTBIND136 error that prevented some apps referencing a SwiftBindings package from building. The fix is in `SwiftBindings.Runtime`. NuGet resolves the lowest version a binding package allows, so add a `PackageReference` to `SwiftBindings.Runtime` 11.1.3 in your app (or update to a binding package built with 11.1.3) and rebuild.

## Highlights

- **No more SWIFTBIND136 on non-SwiftBindings packages** — the check that verifies each SwiftBindings package resolves to a single copy now ignores other packages. Previously, unrelated packages with a similar folder layout, such as `Microsoft.Maui.Core` 10.x, triggered SWIFTBIND136 and broke MAUI app builds.

## Reported issues fixed

- **[#51](https://github.com/justinwojo/swift-dotnet-bindings/issues/51) — SWIFTBIND136 on `Microsoft.Maui.Core`** — MAUI apps referencing a SwiftBindings binding package failed to build with SWIFTBIND136 reporting `Microsoft.Maui.Core`. They now build, and you can remove the empty `_SwiftBindingsCheckPackageCopies` workaround target from `Directory.Build.targets`.

## Packages

| Package                  | Version |
|--------------------------|---------|
| SwiftBindings.Runtime    | 11.1.3  |
| SwiftBindings.Sdk        | 11.1.3  |
| SwiftBindings.Templates  | 11.1.3  |

`SwiftBindings.Apple` stays at 27.2.1. See the [GitHub wiki](https://github.com/justinwojo/swift-dotnet-bindings/wiki) for installation and usage.
