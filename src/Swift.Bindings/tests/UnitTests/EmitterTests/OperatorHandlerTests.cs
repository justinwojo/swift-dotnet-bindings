// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable annotations

using System.IO;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// Tests for the OperatorHandler class.
/// </summary>
public class OperatorHandlerTests
{
    [Theory]
    [InlineData("+", "PInvoke_op_Addition", null)]
    [InlineData("-", "PInvoke_op_Subtraction", null)]
    [InlineData("*", "PInvoke_op_Multiply", null)]
    [InlineData("/", "PInvoke_op_Division", null)]
    [InlineData("%", "PInvoke_op_Modulus", null)]
    [InlineData("==", "PInvoke_op_Equality", "!=")]
    [InlineData("!=", "PInvoke_op_Inequality", "==")]
    [InlineData("<", "PInvoke_op_LessThan", ">")]
    [InlineData(">", "PInvoke_op_GreaterThan", "<")]
    [InlineData("<=", "PInvoke_op_LessThanOrEqual", ">=")]
    [InlineData(">=", "PInvoke_op_GreaterThanOrEqual", "<=")]
    [InlineData("&", "PInvoke_op_BitwiseAnd", null)]
    [InlineData("|", "PInvoke_op_BitwiseOr", null)]
    [InlineData("^", "PInvoke_op_ExclusiveOr", null)]
    [InlineData("<<", "PInvoke_op_LeftShift", null)]
    [InlineData(">>", "PInvoke_op_RightShift", null)]
    [InlineData("!", "PInvoke_op_LogicalNot", null)]
    [InlineData("~", "PInvoke_op_OnesComplement", null)]
    public void SupportedOperator_MapsToCSharpSymbolImportAndPair(string symbol, string import, string? pair)
    {
        Assert.True(OperatorHandler.IsSupportedOperator(symbol));
        Assert.Equal(symbol, OperatorHandler.GetCSharpOperator(symbol));
        Assert.Equal(import, OperatorHandler.GetPInvokeMethodName(symbol));
        Assert.Equal(pair, OperatorHandler.GetRequiredPairedOperator(symbol));
    }

    [Theory]
    [InlineData("??")]
    [InlineData("?.")]
    [InlineData("=>")]
    [InlineData("&&")]
    [InlineData("||")]
    [InlineData("+=")]
    [InlineData("-=")]
    [InlineData("*=")]
    [InlineData("...")]
    [InlineData("..<")]
    [InlineData("~=")]
    [InlineData("&+")]
    [InlineData("&-")]
    [InlineData("&*")]
    [InlineData("&<<")]
    [InlineData("&>>")]
    [InlineData("&<<=")]
    [InlineData("&>>=")]
    public void IsSupportedOperator_WithUnsupportedOperator_ReturnsFalse(string symbol)
    {
        Assert.False(OperatorHandler.IsSupportedOperator(symbol));
        Assert.Null(OperatorHandler.GetCSharpOperator(symbol));
    }

    #region HasExplicitEqualityOperator Tests

    [Fact]
    public void HasExplicitEqualityOperator_WithEqualityOperator_ReturnsTrue()
    {
        var operators = new List<OperatorDecl>
        {
            CreateOperatorDecl("==", OperatorKind.Binary),
            CreateOperatorDecl("+", OperatorKind.Binary)
        };

        Assert.True(OperatorHandler.HasExplicitEqualityOperator(operators));
    }

    [Fact]
    public void HasExplicitEqualityOperator_WithoutEqualityOperator_ReturnsFalse()
    {
        var operators = new List<OperatorDecl>
        {
            CreateOperatorDecl("+", OperatorKind.Binary),
            CreateOperatorDecl("-", OperatorKind.Binary)
        };

        Assert.False(OperatorHandler.HasExplicitEqualityOperator(operators));
    }

    [Fact]
    public void HasExplicitEqualityOperator_WithEmptyList_ReturnsFalse()
    {
        var operators = new List<OperatorDecl>();
        Assert.False(OperatorHandler.HasExplicitEqualityOperator(operators));
    }

    #endregion

    #region HasExplicitInequalityOperator Tests

    [Fact]
    public void HasExplicitInequalityOperator_WithInequalityOperator_ReturnsTrue()
    {
        var operators = new List<OperatorDecl>
        {
            CreateOperatorDecl("!=", OperatorKind.Binary),
            CreateOperatorDecl("+", OperatorKind.Binary)
        };

        Assert.True(OperatorHandler.HasExplicitInequalityOperator(operators));
    }

    [Fact]
    public void HasExplicitInequalityOperator_WithoutInequalityOperator_ReturnsFalse()
    {
        var operators = new List<OperatorDecl>
        {
            CreateOperatorDecl("+", OperatorKind.Binary),
            CreateOperatorDecl("==", OperatorKind.Binary)
        };

        Assert.False(OperatorHandler.HasExplicitInequalityOperator(operators));
    }

    #endregion

    #region Pair Synthesis Emission Tracking Tests

    [Fact]
    public void ValidateAndEmitPairs_WhenPrimaryOperatorWasNotEmitted_DoesNotSynthesizePair()
    {
        var opDecl = CreateOperatorDecl("==", OperatorKind.Binary);
        var handler = new OperatorHandler(new NullLogger<OperatorHandler>());
        using var output = new StringWriter();
        var csWriter = new CSharpWriter(output);
        var emittedSymbols = new HashSet<string>();

        handler.ValidateAndEmitPairs(csWriter, new List<OperatorDecl> { opDecl }, "Point", emittedSymbols);

        Assert.DoesNotContain("operator !=", output.ToString());
        Assert.DoesNotContain("!=", emittedSymbols);
    }

    [Fact]
    public void ValidateAndEmitPairs_WhenPrimaryOperatorWasEmitted_SynthesizesPair()
    {
        var opDecl = CreateOperatorDecl("==", OperatorKind.Binary);
        var handler = new OperatorHandler(new NullLogger<OperatorHandler>());
        using var output = new StringWriter();
        var csWriter = new CSharpWriter(output);
        var emittedSymbols = new HashSet<string> { "==" };

        handler.ValidateAndEmitPairs(csWriter, new List<OperatorDecl> { opDecl }, "Point", emittedSymbols);

        Assert.Contains("public static bool operator !=(Point left, Point right)", output.ToString());
        Assert.Contains("!=", emittedSymbols);
    }

    #endregion

    #region Bug #12 Regression — GetPInvokeMethodName Sanitization

    [Fact]
    public void GetPInvokeMethodName_UnknownSymbol_ReturnsSanitizedName()
    {
        // Unknown operator symbol with no alphanumeric chars → "PInvoke_op_"
        var result = OperatorHandler.GetPInvokeMethodName("??");
        Assert.Equal("PInvoke_op_", result);
    }

    [Fact]
    public void GetPInvokeMethodName_MixedInvalidChars_FiltersAll()
    {
        // All special chars are filtered out → "PInvoke_op_"
        var result = OperatorHandler.GetPInvokeMethodName("&+=");
        Assert.Equal("PInvoke_op_", result);
    }

    #endregion

    #region Pair Synthesis — Comparison Operators

    [Fact]
    public void ValidateAndEmitPairs_LessThan_SynthesizesGreaterThan()
    {
        var opDecl = CreateOperatorDecl("<", OperatorKind.Binary);
        var handler = new OperatorHandler(new NullLogger<OperatorHandler>());
        using var output = new StringWriter();
        var csWriter = new CSharpWriter(output);
        var emittedSymbols = new HashSet<string> { "<" };

        handler.ValidateAndEmitPairs(csWriter, new List<OperatorDecl> { opDecl }, "Point", emittedSymbols);

        Assert.Contains("operator >", output.ToString());
        Assert.Contains(">", emittedSymbols);
    }

    [Fact]
    public void ValidateAndEmitPairs_GreaterThan_SynthesizesLessThan()
    {
        var opDecl = CreateOperatorDecl(">", OperatorKind.Binary);
        var handler = new OperatorHandler(new NullLogger<OperatorHandler>());
        using var output = new StringWriter();
        var csWriter = new CSharpWriter(output);
        var emittedSymbols = new HashSet<string> { ">" };

        handler.ValidateAndEmitPairs(csWriter, new List<OperatorDecl> { opDecl }, "Point", emittedSymbols);

        Assert.Contains("operator <", output.ToString());
        Assert.Contains("<", emittedSymbols);
    }

    [Fact]
    public void ValidateAndEmitPairs_LessEqual_SynthesizesGreaterEqual()
    {
        var opDecl = CreateOperatorDecl("<=", OperatorKind.Binary);
        var handler = new OperatorHandler(new NullLogger<OperatorHandler>());
        using var output = new StringWriter();
        var csWriter = new CSharpWriter(output);
        var emittedSymbols = new HashSet<string> { "<=" };

        handler.ValidateAndEmitPairs(csWriter, new List<OperatorDecl> { opDecl }, "Point", emittedSymbols);

        Assert.Contains("operator >=", output.ToString());
        Assert.Contains(">=", emittedSymbols);
    }

    [Fact]
    public void ValidateAndEmitPairs_GreaterEqual_SynthesizesLessEqual()
    {
        var opDecl = CreateOperatorDecl(">=", OperatorKind.Binary);
        var handler = new OperatorHandler(new NullLogger<OperatorHandler>());
        using var output = new StringWriter();
        var csWriter = new CSharpWriter(output);
        var emittedSymbols = new HashSet<string> { ">=" };

        handler.ValidateAndEmitPairs(csWriter, new List<OperatorDecl> { opDecl }, "Point", emittedSymbols);

        Assert.Contains("operator <=", output.ToString());
        Assert.Contains("<=", emittedSymbols);
    }

    #endregion

    #region Helper Methods

    private static OperatorDecl CreateOperatorDecl(string symbol, OperatorKind kind, bool isPrefix = true)
    {
        var methodDecl = new MethodDecl
        {
            Name = symbol,
            MangledName = $"$s{symbol}",
            MethodType = MethodType.Static,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                // Return type
                new ArgumentDecl
                {
                    SwiftTypeSpec = new NamedTypeSpec("Swift.Bool"),
                    Name = "",
                    PrivateName = "",
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = null,
                    ModuleDecl = null
                },
                // First parameter
                new ArgumentDecl
                {
                    SwiftTypeSpec = new NamedTypeSpec("TestModule.Point"),
                    Name = "left",
                    PrivateName = "",
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = null,
                    ModuleDecl = null
                }
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = null,
            ModuleDecl = null,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false
        };

        // Add second parameter for binary operators
        if (kind == OperatorKind.Binary)
        {
            methodDecl.CSSignature.Add(new ArgumentDecl
            {
                SwiftTypeSpec = new NamedTypeSpec("TestModule.Point"),
                Name = "right",
                PrivateName = "",
                IsInOut = false,
                IsGeneric = false,
                ParentDecl = null,
                ModuleDecl = null
            });
        }

        return new OperatorDecl
        {
            Name = symbol,
            OperatorSymbol = symbol,
            Kind = kind,
            IsPrefix = isPrefix,
            UnderlyingMethod = methodDecl,
            ParentDecl = null,
            ModuleDecl = null
        };
    }

    #endregion
}
