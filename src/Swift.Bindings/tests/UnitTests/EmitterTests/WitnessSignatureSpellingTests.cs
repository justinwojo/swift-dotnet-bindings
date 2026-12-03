// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// Signature facts a synthesized protocol witness must reproduce for the conformance checker to
/// accept it: the typed-throws error, and whether a requirement is only distinguishable from a
/// sibling by its return type.
/// </summary>
public class WitnessSignatureSpellingTests
{
    [Theory]
    [InlineData(true, null, " throws")]
    [InlineData(false, null, "")]
    [InlineData(true, "TestModule.LoaderError", " throws(TestModule.LoaderError)")]
    public void RenderThrowsClause_PreservesEffects(bool throws, string? errorType, string expected)
    {
        var method = TestDecls.Method("count", throws: throws);
        if (errorType is not null)
            method.ThrownErrorType = new NamedTypeSpec(errorType);

        Assert.Equal(expected, EveryProtocolEmitter.RenderThrowsClause(method, throws));
    }

    [Fact]
    public void RenderThrowsClause_ARethrowsRequirement_IsWitnessedRethrows()
    {
        // A `throws` witness does not satisfy a `rethrows` requirement; a `rethrows` one does.
        var method = TestDecls.Method("write", throws: true);
        method.IsRethrows = true;

        Assert.Equal(" rethrows", EveryProtocolEmitter.RenderThrowsClause(method, true));
        // A witness that is not throwing at all (a non-throwing closure stub) stays so.
        Assert.Equal("", EveryProtocolEmitter.RenderThrowsClause(method, false));
    }

    [Fact]
    public void IsReturnTypeOnlyOverloadPair_RequiresIdenticalParametersAndDistinctReturns()
    {
        var token = TestDecls.Param("token", new NamedTypeSpec("Swift.String"));
        var code = TestDecls.Method("enroll", parameters: new[] { token }, returnType: new NamedTypeSpec("Swift.Int32"));
        var ticket = TestDecls.Method("enroll", parameters: new[] { token }, returnType: new NamedTypeSpec("TestModule.Ticket"));

        Assert.True(MethodWrapperEmitter.IsReturnTypeOnlyOverloadPair(code, ticket));
        Assert.False(MethodWrapperEmitter.IsReturnTypeOnlyOverloadPair(code, code), "same return");
        var email = TestDecls.Param("email", new NamedTypeSpec("Swift.String"));
        var withEmail = TestDecls.Method("enroll", parameters: new[] { token, email }, returnType: new NamedTypeSpec("TestModule.Ticket"));
        Assert.False(MethodWrapperEmitter.IsReturnTypeOnlyOverloadPair(code, withEmail), "different arity");
    }

}
