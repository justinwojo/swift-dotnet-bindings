// Copyright (c) Microsoft Corporation.
// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using BindingsGeneration.Demangling;
using Xunit;

namespace BindingsGeneration.Tests;

public class BasicDemanglingTests
{
    [Fact]
    public void FromTbd_DistinguishesWitnessTablesMetadataAccessorsAndDispatchThunks()
    {
        const string witness = "$s20GenericTestFramework6ThingyCAA7StanleyAAWP";
        const string otherWitness = "$s20GenericTestFramework6ThingyCAA8IsItRealAAWP";
        const string nestedWitness = "$s20GenericTestFramework3FooC6ThingyCAA8IsItRealAAWP";
        const string metadata = "$s22GeneralHackingNonsense12ThisIsAClassCMa";
        const string genericMetadata = "$s22GeneralHackingNonsense6DupletVMa";
        const string method = "$s22GeneralHackingNonsense12ThisIsAClassC12identityFunc1aS2i_tFTj";
        const string allocator = "$s22GeneralHackingNonsense12ThisIsAClassCACycfCTj";

        var symbols = new[] { witness, otherWitness, nestedWitness, metadata, genericMetadata, method, allocator };
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, $"""
                --- !tapi-tbd
                tbd-version: 4
                targets: [ arm64-ios-simulator ]
                install-name: '@rpath/GenericTestFramework.framework/GenericTestFramework'
                exports:
                  - targets: [ arm64-ios-simulator ]
                    symbols: [ {string.Join(", ", symbols.Select(symbol => $"'_{symbol}'"))} ]
                """);
            using var logs = new CapturingLoggerFactory();
            var result = DemanglingResults.FromTbd(path, logs);
            Assert.Empty(result.Errors);
            Assert.Equal(symbols.Order(StringComparer.Ordinal), result.AllSymbols.Order(StringComparer.Ordinal));
            Assert.Equal(
                new[]
                {
                    (witness, "GenericTestFramework.Thingy", "GenericTestFramework.Stanley"),
                    (otherWitness, "GenericTestFramework.Thingy", "GenericTestFramework.IsItReal"),
                    (nestedWitness, "GenericTestFramework.Foo.Thingy", "GenericTestFramework.IsItReal"),
                }.OrderBy(item => item.Item1, StringComparer.Ordinal),
                result.ProtocolWitnessTables.Select(table => (table.Symbol, table.ImplementingType.Name, table.ProtocolType.Name))
                    .OrderBy(item => item.Symbol, StringComparer.Ordinal));
            Assert.Equal(
                new[] { (metadata, "GeneralHackingNonsense.ThisIsAClass"), (genericMetadata, "GeneralHackingNonsense.Duplet") }
                    .OrderBy(item => item.Item1, StringComparer.Ordinal),
                result.MetadataAccessors.Select(entry => (entry.Symbol, entry.TypeSpec.Name))
                    .OrderBy(item => item.Symbol, StringComparer.Ordinal));

            var functions = result.DispatchThunks.ToDictionary(thunk => thunk.Symbol, thunk => thunk.Function);
            Assert.Equal(new[] { method, allocator }.Order(StringComparer.Ordinal), functions.Keys.Order(StringComparer.Ordinal));
            foreach (var (symbol, function) in functions)
            {
                Assert.True(function.Provenance.IsInstance, $"{symbol}: expected an instance thunk");
                Assert.Equal("GeneralHackingNonsense.ThisIsAClass", function.Provenance.InstanceType!.Name);
            }
            Assert.Equal("identityFunc", functions[method].Name);
            Assert.Equal("a: Swift.Int", Assert.Single(functions[method].ParameterList.Elements).ToString());
            Assert.Equal("Swift.Int", functions[method].Return.ToString());
            Assert.Equal("__allocating_init", functions[allocator].Name);
            Assert.Empty(functions[allocator].ParameterList.Elements);
            Assert.Equal("GeneralHackingNonsense.ThisIsAClass", Assert.IsType<NamedTypeSpec>(functions[allocator].Return).Name);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void TestFailDemangleNonsense()
    {
        var symbol = "_$ThisIsJustGarbage";
        var demangler = new Swift5Demangler();
        var result = demangler.Run(symbol);
        var err = result as ReductionError;
        Assert.NotNull(err);
        Assert.Equal("No rule for node FirstElementMarker", err.Message);
    }

    [Fact]
    public void TestOtherProtocolConformanceDescriptor()
    {
        var symbol = "_$s10someclient14CSAgeableProxyCAA7AgeableAAMc";
        var demangler = new Swift5Demangler();
        var result = demangler.Run(symbol);
        var conf = result as ProtocolConformanceDescriptorReduction;
        Assert.NotNull(conf);
        Assert.Equal("someclient.CSAgeableProxy", conf.ImplementingType.Name);
        Assert.Equal("someclient.Ageable", conf.ProtocolType.Name);
        Assert.Equal("someclient", conf.Module);
    }

    [Fact]
    public void TestFuncWithTuple()
    {
        var symbol = "_$s17unitHelpFrawework10ReturnsInt3arg1cS2u1a_Si1bt_SitF";
        var demangler = new Swift5Demangler();
        var result = demangler.Run(symbol);
        var func = result as FunctionReduction;
        Assert.NotNull(func);
        Assert.Equal("ReturnsInt", func.Function.Name);
        var returnType = func.Function.Return as NamedTypeSpec;
        Assert.NotNull(returnType);
        Assert.Equal("Swift.UInt", returnType.Name);
        var args = func.Function.ParameterList;
        Assert.Equal(2, args.Elements.Count);
        var firstarg = args.Elements[0] as TupleTypeSpec;
        Assert.NotNull(firstarg);
        Assert.Equal("arg", firstarg.TypeLabel);
        Assert.Equal(2, firstarg.Elements.Count);
        Assert.Equal("arg: (a: Swift.UInt, b: Swift.Int)", firstarg.ToString());
        var secondarg = args.Elements[1] as NamedTypeSpec;
        Assert.NotNull(secondarg);
        Assert.Equal("c", secondarg.TypeLabel);
        Assert.Equal("Swift.Int", secondarg.Name);
    }

    [Fact]
    public void TestFuncNoArgs()
    {
        var symbol = "_$s22GeneralHackingNonsense12ThisIsAClassC11returnSevenSiyF";
        var demangler = new Swift5Demangler();
        var result = demangler.Run(symbol);
        var func = result as FunctionReduction;
        Assert.NotNull(func);
        var provenance = func.Function.Provenance;
        Assert.True(provenance.IsInstance);
        Assert.Equal("GeneralHackingNonsense.ThisIsAClass", provenance.InstanceType!.Name);
        Assert.Empty(func.Function.ParameterList.Elements);
        var returnType = func.Function.Return as NamedTypeSpec;
        Assert.NotNull(returnType);
        Assert.Equal("Swift.Int", returnType.Name);
    }

    [Fact]
    public void TestFuncNoLabels()
    {
        var symbol = "_$s22GeneralHackingNonsense12ThisIsAClassC22noPublicParameterNamesyS2i_SitF";
        var demangler = new Swift5Demangler();
        var result = demangler.Run(symbol);
        var func = result as FunctionReduction;
        Assert.NotNull(func);
        var provenance = func.Function.Provenance;
        Assert.True(provenance.IsInstance);
        Assert.Equal("GeneralHackingNonsense.ThisIsAClass", provenance.InstanceType!.Name);
        Assert.Equal(2, func.Function.ParameterList.Elements.Count);
        Assert.Equal("(Swift.Int, Swift.Int)", func.Function.ParameterList.ToString());
        var returnType = func.Function.Return as NamedTypeSpec;
        Assert.NotNull(returnType);
        Assert.Equal("Swift.Int", returnType.Name);
    }


    [Fact]
    public void TestFuncFewLabels()
    {
        var symbol = "_$s22GeneralHackingNonsense12ThisIsAClassC23fewPublicParameterNames_1b_S2i_S2itF";
        var demangler = new Swift5Demangler();
        var result = demangler.Run(symbol);
        var func = result as FunctionReduction;
        Assert.NotNull(func);
        var provenance = func.Function.Provenance;
        Assert.True(provenance.IsInstance);
        Assert.Equal("GeneralHackingNonsense.ThisIsAClass", provenance.InstanceType!.Name);
        Assert.Equal(3, func.Function.ParameterList.Elements.Count);
        Assert.Equal("(Swift.Int, b: Swift.Int, Swift.Int)", func.Function.ParameterList.ToString());
        var returnType = func.Function.Return as NamedTypeSpec;
        Assert.NotNull(returnType);
        Assert.Equal("Swift.Int", returnType.Name);
    }



    [Fact]
    public void TestUnknownEntry()
    {
        var symbol = "_$ss5print_9separator10terminatoryypd_S2StFfA0_"; // default argument initializer
        var demangler = new Swift5Demangler();
        var result = demangler.Run(symbol);
        var error = result as ReductionError;
        Assert.NotNull(error);
        Assert.Equal(ReductionErrorSeverity.Low, error.Severity);
    }

    [Fact]
    public void TestConformanceWithGeneric()
    {
        var symbol = "_$sSayxGSlsMc";
        var result = new Swift5Demangler().Run(symbol);
        var proto = result as ProtocolConformanceDescriptorReduction;
        Assert.NotNull(proto);
        Assert.Equal("Swift.Array<T_0_0>", proto.ImplementingType.ToString());
        Assert.Equal("Swift.Collection", proto.ProtocolType.ToString());
    }

    [Fact]
    public void TestGenericWithAssociatedType()
    {
        var symbol = "_$ss16IndexingIteratorV4next7ElementQzSgyF";
        var result = new Swift5Demangler().Run(symbol);
        var func = result as FunctionReduction;
        Assert.NotNull(func);
        Assert.Equal("Swift.IndexingIterator.next() -> Swift.Optional<T_0_0.Element>", func.Function.ToString());
    }

    [Fact]
    public void TestThrowFunc()
    {
        var symbol = "_$ss15withUnsafeBytes2of_q_x_q_SWKXEtKr0_lF";
        var result = new Swift5Demangler().Run(symbol);
        var func = result as FunctionReduction;
        Assert.NotNull(func);
        Assert.Equal("Swift.withUnsafeBytes<T_0_0, T_0_1>(of: T_0_0, (Swift.UnsafeRawBufferPointer) throws -> T_0_1) -> T_0_1", func.Function.ToString());
    }
}
