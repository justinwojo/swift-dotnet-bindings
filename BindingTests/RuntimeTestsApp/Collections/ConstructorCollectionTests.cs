// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using Swift;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Collections;

/// <summary>
/// Tests for constructors that accept integer, string and existential arrays, and for
/// the existential array property getter.
/// </summary>
public class ConstructorCollectionTests : TestBase
{
    public ConstructorCollectionTests(TestResults results) : base(results) { }

    public void TestDataBufferGetCount()
    {
        var cases = new (string Label, int[] Values, int Sum, int? First)[]
        {
            ("[99, 100, 101]", new[] { 99, 100, 101 }, 300, 99),
            ("[42]", new[] { 42 }, 42, 42),
            ("empty", Array.Empty<int>(), 0, null),
        };
        foreach (var (label, values, sum, first) in cases)
        {
            using var array = new SwiftArray<int>();
            foreach (int value in values)
                array.Append(value);

            using var buffer = new DataBuffer(array);
            AssertEqual(values.Length, buffer.GetCount(), $"DataBuffer({label}).GetCount()");
            AssertEqual(sum, buffer.Sum(), $"DataBuffer({label}).Sum()");
            AssertEqual(first, buffer.GetFirst(), $"DataBuffer({label}).GetFirst()");
        }
    }

    public void TestPathResolverFullPath()
    {
        foreach (var (components, path) in new[]
        {
            (new[] { "usr", "local", "bin" }, "usr.local.bin"),
            (new[] { "root" }, "root"),
        })
        {
            using var resolver = new PathResolver(components);
            AssertEqual(components.Length, resolver.GetDepth(), $"PathResolver for {path} has the expected depth");
            AssertEqual(path, resolver.GetFullPath(), $"PathResolver for {path} joins the path components");
        }
    }

    public void TestLabeledBufferDescribe()
    {
        using var array = new SwiftArray<int>();
        array.Append(10);
        array.Append(20);
        array.Append(30);
        using var buffer = new LabeledBuffer("Scores", array);
        AssertEqual("Scores: 3 items", buffer.GetDescribe(), "LabeledBuffer(Scores) describes all three items");
    }

    public void TestLabeledBufferEmptyData()
    {
        using var array = new SwiftArray<int>();
        using var buffer = new LabeledBuffer("Empty", array);
        AssertEqual("Empty: 0 items", buffer.GetDescribe(), "LabeledBuffer(Empty) retains the label and zero count");
    }

    // Existential array construction exercises SwiftArray<ExistentialContainer1> initialization
    // under NativeAOT, which used to throw when the native specialization was unavailable.
    public void TestProcessingPipelineWithExistentialArray()
    {
        {
            var input = new IProcessingMode[] { new SimpleMode(), new StrictMode() };
            using var pipeline = new ProcessingPipeline(input);
            AssertEqual(2, pipeline.GetModeCount(), "ProcessingPipeline constructor accepts SimpleMode and StrictMode");
        }

        {
            using var pipeline = new ProcessingPipeline(Array.Empty<IProcessingMode>());
            AssertEqual(0, pipeline.GetModeCount(), "ProcessingPipeline constructor accepts an empty existential array");
        }
    }

    // The getter projects a usable C# proxy for each Swift element in order.
    public void TestProcessingPipelineModesGetterProjection()
    {
        {
            var input = new IProcessingMode[] { new SimpleMode(), new StrictMode() };
            using var pipeline = new ProcessingPipeline(input);

            IReadOnlyList<IProcessingMode> modes = pipeline.Modes;
            AssertTrue(modes is not null, "Populated ProcessingPipeline.Modes returns a list");
            AssertEqual(2, modes!.Count, "Populated ProcessingPipeline.Modes has two proxies");
            AssertEqual("simple", modes[0].ModeName, "ProcessingPipeline.Modes[0] dispatches SimpleMode.ModeName");
            AssertEqual("strict", modes[1].ModeName, "ProcessingPipeline.Modes[1] dispatches StrictMode.ModeName");
            AssertTrue(modes[1].Validate(500), "Projected StrictMode accepts 500");
            AssertFalse(modes[1].Validate(-1), "Projected StrictMode rejects -1");
        }

        {
            using var pipeline = new ProcessingPipeline(Array.Empty<IProcessingMode>());
            IReadOnlyList<IProcessingMode> modes = pipeline.Modes;
            AssertTrue(modes is not null, "Empty ProcessingPipeline.Modes returns a list");
            AssertEqual(0, modes!.Count, "Empty ProcessingPipeline.Modes has zero proxies");
        }
    }
}
