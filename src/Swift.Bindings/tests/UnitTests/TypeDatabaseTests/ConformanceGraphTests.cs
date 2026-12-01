// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// Tests for ConformanceGraph CRUD operations and resolution logic.
/// </summary>
public class ConformanceGraphTests
{
    [Fact]
    public void WitnessLifecycle_ResolvesAddedAndOverwrittenEntries()
    {
        var graph = new ConformanceGraph();
        const string cursor = "RecordStore.SQLStatementCursor";
        const string protocol = "RecordStore.Cursor";
        const string associatedType = "Element";

        Assert.Equal(0, graph.Count);
        Assert.False(graph.TryResolve(cursor, protocol, associatedType, out var missing));
        Assert.Null(missing);

        graph.AddWitness(cursor, protocol, associatedType, new NamedTypeSpec("RecordStore.Statement"));
        Assert.Equal(1, graph.Count);
        Assert.True(graph.TryResolve(cursor, protocol, associatedType, out var statement));
        Assert.Equal("RecordStore.Statement", statement!.ToString());

        graph.AddWitness(cursor, protocol, associatedType, new NamedTypeSpec("Swift.String"));
        Assert.Equal(1, graph.Count);
        Assert.True(graph.TryResolve(cursor, protocol, associatedType, out var updated));
        Assert.Equal("Swift.String", updated!.ToString());

        graph.AddWitness("RecordStore.RowCursor", protocol, associatedType, new NamedTypeSpec("RecordStore.Row"));
        Assert.Equal(2, graph.Count);
    }

    [Fact]
    public void Ambiguity_SameTypeTwoProtocols_CorrectPerProtocolResolution()
    {
        // A type can conform to two protocols that both define "Element"
        // but map it to different concrete types
        var graph = new ConformanceGraph();

        graph.AddWitness("MyModule.MyCollection", "Swift.Sequence", "Element", new NamedTypeSpec("Swift.Int"));
        graph.AddWitness("MyModule.MyCollection", "MyModule.Container", "Element", new NamedTypeSpec("Swift.String"));

        Assert.True(graph.TryResolve("MyModule.MyCollection", "Swift.Sequence", "Element", out var seqResult));
        Assert.Equal("Swift.Int", seqResult!.ToString());

        Assert.True(graph.TryResolve("MyModule.MyCollection", "MyModule.Container", "Element", out var containerResult));
        Assert.Equal("Swift.String", containerResult!.ToString());
    }

    [Fact]
    public void GenericForwarding_ReturnsGenericParam()
    {
        // RecordCursor<Record> : Cursor → Element = τ_0_0
        var graph = new ConformanceGraph();
        var genericParam = new NamedTypeSpec("τ_0_0");

        graph.AddWitness("RecordStore.RecordCursor", "RecordStore.Cursor", "Element", genericParam);

        Assert.True(graph.TryResolve("RecordStore.RecordCursor", "RecordStore.Cursor", "Element", out var result));
        Assert.Equal("τ_0_0", result!.ToString());
    }

    [Fact]
    public void ChainedReference_ReturnsAssociatedTypeReferenceSpec()
    {
        // Chained: Fetcher → τ_0_0.Fetcher (an AssociatedTypeReferenceSpec)
        var graph = new ConformanceGraph();
        var chained = new AssociatedTypeReferenceSpec("τ_0_0", "Fetcher");

        graph.AddWitness("RecordStore.SomeType", "RecordStore.SomeProtocol", "Fetcher", chained);

        Assert.True(graph.TryResolve("RecordStore.SomeType", "RecordStore.SomeProtocol", "Fetcher", out var result));
        Assert.IsType<AssociatedTypeReferenceSpec>(result);
        Assert.Equal("τ_0_0.Fetcher", result!.ToString());
    }
}
