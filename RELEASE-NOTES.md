# SwiftBindings.Apple 27.2.2

This release fixes a SWIFTBIND136 error that prevented MAUI apps referencing `SwiftBindings.Apple` from building. Update `SwiftBindings.Apple` to 27.2.2, which requires `SwiftBindings.Runtime` 11.1.3 or later.

## Highlights

- **MAUI apps build again** — with `SwiftBindings.Apple` 27.2.1, NuGet resolved `SwiftBindings.Runtime` 11.1.0, whose package check incorrectly reported `Microsoft.Maui.Core` as malformed. Version 27.2.2 has no API changes and raises the minimum to the fixed `SwiftBindings.Runtime` 11.1.3.

## Packages

| Package             | Version |
|---------------------|---------|
| SwiftBindings.Apple | 27.2.2  |

`SwiftBindings.Runtime`, `SwiftBindings.Sdk` and `SwiftBindings.Templates` are unchanged at 11.1.3. The `SwiftBindings.Apple.*` framework packages, such as `SwiftBindings.Apple.StoreKit2`, are also at 27.2.2. See the [GitHub wiki](https://github.com/justinwojo/swift-dotnet-bindings/wiki) for installation and usage.
