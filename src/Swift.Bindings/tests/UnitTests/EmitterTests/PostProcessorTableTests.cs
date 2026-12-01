// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using System.Collections.Generic;
using System.Linq;
using Xunit;

namespace BindingsGeneration.Tests;

public class PostProcessorTableTests
{
    [Fact]
    public void PostProcessors_HaveTheExpectedAdaptersAndScopes()
    {
        var expected = new (Type Adapter, PostProcessorScope Scope)[]
        {
            (typeof(DefaultParameterOverloadPostProcessor), PostProcessorScope.All),
            (typeof(CompletionHandlerPostProcessor), PostProcessorScope.MethodsOnly),
            (typeof(MarkerProtocolOverloadPostProcessor), PostProcessorScope.MethodsOnly),
            // Constructors also need narrow overloads so they accept the same integer range as the narrowed API.
            (typeof(NativeIntOverloadPostProcessor), PostProcessorScope.All),
            (typeof(ThrowingClosureSimplificationPostProcessor), PostProcessorScope.MethodsOnly),
            (typeof(UrlStringConvenienceOverloadPostProcessor), PostProcessorScope.MethodsOnly),
        };

        Assert.Equal(expected.OrderBy(item => item.Adapter.Name),
            MethodHandler.PostProcessors.Select(adapter => (adapter.GetType(), adapter.Scope)).OrderBy(item => item.Item1.Name));
    }

    [Fact]
    public void PostProcessors_DefaultParameterOverloadRunsFirst()
    {
        Assert.IsType<DefaultParameterOverloadPostProcessor>(MethodHandler.PostProcessors[0]);
    }
}
