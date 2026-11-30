# SwiftBindings 11.0.0

SwiftBindings 11.0.0 is here, our biggest release by far (484 commits touching over 1,400 files), adding support for .NET 11 and Xcode 27.2. You can target .NET 10 with Xcode 26.3 or 27.2, or .NET 11 with Xcode 27.2. On .NET 11, iOS, tvOS, and Mac Catalyst apps run on CoreCLR in both Debug and Release. A single binding package can now serve every one of those toolchains.

Every binding must be regenerated with 11.0.0 because builds and apps refuse 0.x bindings.

## Highlights

- **.NET 11 and Xcode 27.2** — target `net11.0-<platform>` for .NET 11, or stay on .NET 10 with Xcode 26.3 or 27.2.
- **One package for every toolchain** — a binding package can carry one copy per .NET and Xcode pairing, merged with the `SwiftBindingsMergePackages` target, and each app picks up the copy for its own toolchain.
- **Builds check the bindings they reference** — a build fails with `SWIFTBIND144` when a referenced binding was built with a `SwiftBindings.Sdk` minor version that doesn't match the resolved `SwiftBindings.Runtime` (including all 0.x bindings), instead of the app failing at launch. On Mono and .NET 11 CoreCLR, app builds also refuse any binding whose Swift calls can't be verified as safe (`SWIFTBIND132`), and any member that can't be called safely throws `SwiftTransitionUnsupportedException` instead of crashing.
- **Fewer crashes from objects freed too early** — objects passed to Swift, returned from a C# closure, or held in arrays, dictionaries, and sets now stay alive until Swift finishes with them, preventing .NET 11 and NativeAOT from freeing them mid-call. Sets and dictionaries also compare keys the way Swift does, including sets of arrays, and a `nil` key comes back as `null`.

## Behaviour changes

- **Collections of class instances have new element types** — members that used `IntPtr` for these now use `SwiftArray<SwiftObjectKey<…>>`, `SwiftSet<C>` or `SwiftDictionary<C, V>`.
- **Swift enum cases have new integer values** — names are unchanged, but code that stores or compares the raw integers needs updating. A Swift enum used only as a namespace is now a static class, so `using X.Y;` becomes `using static X.Y;`.
- **Objective-C API marked unavailable in its headers is no longer bound** — some properties become read-only and some default constructors disappear.

## Other fixes

- Passing an `AnyObject` to Swift or reading one back no longer corrupts memory, a plain C# object or string passed as one throws `ArgumentException`, and awaiting an optional `Any` returns its value.

## Reported issues fixed

- **[#50](https://github.com/justinwojo/swift-dotnet-bindings/issues/50) — MusicUnderstanding** — the iOS 27 framework binds on Xcode 27.2 with .NET 10 or .NET 11, and its session initializer and loudness stream work from C#.
- **[#51](https://github.com/justinwojo/swift-dotnet-bindings/issues/51) — static-library xcframework dependencies** — a binding that depends on an xcframework of static libraries no longer fails to link with `SWIFTBIND051`. Add `ForceLoad="true"` to that `SwiftFrameworkDependency` when the library registers components from static initializers.

## Upstream .NET issues

Bringing Swift interop to CoreCLR on Apple platforms turned up 3 issues in the .NET runtime, which we reported upstream. 11.0.0 works around all 3.

- **[dotnet/runtime#136521](https://github.com/dotnet/runtime/issues/136521) — interpreter registers** — the .NET 11 CoreCLR interpreter used by iOS, tvOS, and Mac Catalyst Debug builds doesn't preserve registers that Swift uses for `self` and errors during Swift calls. Bindings route these calls through generated C bridges instead.
- **[dotnet/runtime#136522](https://github.com/dotnet/runtime/issues/136522) — interpreter argument order** — the CoreCLR interpreter supports Swift's `self` and error parameters only in certain positions, shifting other arguments when they appear elsewhere. Routing these calls through the same C bridges avoids the issue.
- **[dotnet/runtime#136523](https://github.com/dotnet/runtime/issues/136523) — JIT and ReadyToRun crash on an unread Swift error** — the JIT and ReadyToRun compiler crash when a Swift error result isn't read after a Swift call. It's fixed upstream for .NET 12 rather than backported to .NET 10 or 11, and generated bindings always read the error so apps using them aren't exposed.

## Packages

| Package                  | Version         |
|--------------------------|-----------------|
| SwiftBindings.Runtime    | 11.0.0          |
| SwiftBindings.Sdk        | 11.0.0          |
| SwiftBindings.Templates  | 11.0.0          |
| SwiftBindings.Apple      | 27.2.0          |

See the [GitHub wiki](https://github.com/justinwojo/swift-dotnet-bindings/wiki) for installation and usage, and the [Upgrading guide](https://github.com/justinwojo/swift-dotnet-bindings/wiki/Upgrading) for moving from 0.20.x.
