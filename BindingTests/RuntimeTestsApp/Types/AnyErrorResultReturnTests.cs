// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using Swift;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Types;

/// <summary>
/// Tests for <c>Result&lt;T, any Error&gt;</c> return value marshalling — the well-known stdlib
/// error existential as the failure arm. The two factories reproduce a reported
/// <c>Result&lt;BoundClass, any Error&gt;</c> signature. The
/// failure arm surfaces as <c>SwiftResult&lt;T, ExistentialContainer1&gt;</c> (the runtime
/// reconstructs the single-protocol <c>any Error</c> existential metadata for that container).
/// Complements <see cref="ResultReturnTests"/>, which covers concrete-error Result returns.
/// </summary>
public class AnyErrorResultReturnTests : TestBase
{
    public AnyErrorResultReturnTests(TestResults results) : base(results) { }

    public void TestLoadedFromSuccessAndFailure()
    {
        using (var result = AssetLoader.LoadedFrom("song.json"))
        {
            AssertTrue(result.IsSuccess, "LoadedFrom(non-empty): success arm");
            AssertEqual(SwiftResultCase.Success, result.Case, "LoadedFrom(non-empty): Success case");
            using var asset = result.Success;
            AssertEqual("song.json", asset.Name, "LoadedFrom(non-empty): success payload carries the path");
        }

        using (var result = AssetLoader.LoadedFrom(""))
        {
            AssertTrue(result.IsFailure, "LoadedFrom(empty): any Error arm");
            AssertEqual(SwiftResultCase.Failure, result.Case, "LoadedFrom(empty): Failure case");
        }
    }

    public void TestNamedSuccessAndFailure()
    {
        using (var result = AssetLoader.Named("clip"))
        {
            AssertTrue(result.IsSuccess, "Named(non-empty): success arm");
            using var asset = result.Success;
            AssertEqual("clip", asset.Name, "Named(non-empty): success payload carries the name");
        }

        using (var result = AssetLoader.Named(""))
            AssertTrue(result.IsFailure, "Named(empty): any Error arm");
    }

}
