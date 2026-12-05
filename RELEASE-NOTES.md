# SwiftBindings 11.1.1

This patch fixes a regression in 11.1.0 that removed default parameter values from existing overloads in bound libraries. Bindings generated with 11.1.0 keep working with the 11.1.1 runtime, and regenerating them with 11.1.1 applies the fix.

## Other fixes

- **Existing overloads keep their default values** — if a newer Apple SDK adds an overload that accepts the same arguments as an existing one when optional parameters are omitted (as Xcode 27.2 does for RealityFoundation's `DirectionalLightComponent.Shadow`), 11.1.1 removes default values from the new overload instead of the existing one. In 11.1.0, removing defaults from the existing overload broke calls that relied on them and caused packages built for multiple Xcode versions to fail to merge with `SWIFTBIND138`.

## Packages

| Package                  | Version |
|--------------------------|---------|
| SwiftBindings.Runtime    | 11.1.1  |
| SwiftBindings.Sdk        | 11.1.1  |
| SwiftBindings.Templates  | 11.1.1  |

`SwiftBindings.Apple` stays at 27.2.1. See the [GitHub wiki](https://github.com/justinwojo/swift-dotnet-bindings/wiki) for installation and usage.
