# SwiftBindings 11.1.4

This release fixes binding projects that download or unzip their xcframework during the build. To get the fix, update `SwiftBindings.Sdk` to 11.1.4 in your binding project. Apps that only reference a binding package don't need to change anything.

## Highlights

- **`BeforeBuild` targets now run in time** — a target with `BeforeTargets="BeforeBuild"` runs before the SDK looks for xcframeworks, so a clean build can download them. Previously, the build failed with SWIFTBIND003 or SWIFTBIND001.
- **Depend on an xcframework that another project downloads** — add a `ProjectReference` to that project with `ReferenceOutputAssembly="false"` so it is built before the SDK reads your `SwiftFrameworkDependency` items.

## Behaviour changes

- **`ReferenceOutputAssembly="false"` now only sets the build order** — the SDK no longer automatically picks up xcframeworks, types, or native libraries from a project referenced this way. Remove the attribute if your binding relies on that reference for anything beyond build order.

## Other fixes

- **Clearer error for a missing dependency** — a missing `SwiftFrameworkDependency` path now fails the build with SWIFTBIND148, which shows the `ProjectReference` to add if another project supplies the xcframework.

## Reported issues fixed

- **[#53](https://github.com/justinwojo/swift-dotnet-bindings/issues/53) — Build target not triggered before the build** — a download target with `BeforeTargets="BeforeBuild"` ran too late for the SDK to find the xcframework. It now runs first, and the `MaciOSPrepareForBuild` workaround is no longer needed.

## Packages

| Package                  | Version |
|--------------------------|---------|
| SwiftBindings.Runtime    | 11.1.4  |
| SwiftBindings.Sdk        | 11.1.4  |
| SwiftBindings.Templates  | 11.1.4  |

`SwiftBindings.Apple` stays at 27.2.2. See the [GitHub wiki](https://github.com/justinwojo/swift-dotnet-bindings/wiki) for installation and usage.
