// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using Swift;
using SwiftBindingsTestLib;
using SwiftEventHandler = SwiftBindingsTestLib.EventHandler;

namespace RuntimeTestsApp.Patterns;

public class BasicCompositionTests : TestBase
{
    public BasicCompositionTests(TestResults results) : base(results) { }

    public void TestBatchConfigTagCountNil()
    {
        var config = new BatchConfig(name: "Upload", maxRetries: 3, tags: null);
        AssertEqual(3, config.MaxRetries, "Nil-tag config preserves its retry count");
        AssertEqual(0, config.GetTagCount(), "Nil-tag config has zero tags");
        var name = config.GetEffectiveName();
        AssertTrue(name.Contains("Upload"), "Effective name includes the nil-tag config name");
        AssertTrue(name.Contains("3"), "Effective name includes the nil-tag config retry count");

        // The frozen struct contains non-BitwiseCopyable fields.
        var description = TestLibFunctions.DescribeConfig(config);
        AssertTrue(description.Contains("Upload"), "Free function describes the nil-tag config name");
        AssertTrue(description.Contains("no tags"), "Free function describes the nil-tag config as having no tags");
    }

    public void TestBatchConfigTagCountWithTags()
    {
        using var tags = new SwiftArray<int>();
        tags.Append(10);
        tags.Append(20);
        tags.Append(30);
        var config = new BatchConfig(name: "tagged", maxRetries: 1, tags: tags);
        AssertEqual(3, config.GetTagCount(), "Three-tag config returns its tag count");

        using var otherTags = new SwiftArray<int>();
        otherTags.Append(1);
        otherTags.Append(2);
        var otherConfig = new BatchConfig(name: "Build", maxRetries: 1, tags: otherTags);
        var description = TestLibFunctions.DescribeConfig(otherConfig);
        AssertTrue(description.Contains("Build"), "Free function describes the two-tag config name");
        AssertTrue(description.Contains("2 tags"), "Free function describes the two-tag config count");
    }

    public void TestValueAnimalGetSetValue()
    {
        using var animal = new ValueAnimal(name: "Eagle", sound: "Screech", value: 100);
        var summary = animal.GetSummary();
        AssertTrue(summary.Contains("Eagle"), "ValueAnimal summary includes the inherited name");
        AssertTrue(summary.Contains("Screech"), "ValueAnimal summary includes the inherited sound");
        AssertTrue(summary.Contains("100"), "ValueAnimal summary includes the initial value");

        AssertEqual(100, animal.Value, "Concrete property before mutation");
        AssertEqual(100, animal.GetValue(), "Concrete method before mutation");
        animal.SetValue(99);
        AssertEqual(99, animal.GetValue(), "Concrete method after SetValue");
        AssertEqual(99, animal.Value, "Concrete property after SetValue");

        AssertTrue(animal is IHasValue, "ValueAnimal conforms to IHasValue");
        IHasValue hasValue = animal;
        AssertEqual(99, hasValue.Value, "Interface property sees the concrete mutation");
        hasValue.Value = 77;
        AssertEqual(77, hasValue.Value, "Interface property after interface setter");
        AssertEqual(77, animal.GetValue(), "Concrete method sees the interface mutation");
    }

    public void TestRegistryRegisterAndCount()
    {
        using var registry = Registry.Shared;
        AssertNotNull(registry, "Shared registry access");
        registry.Clear();
        try
        {
            AssertEqual(0, registry.GetCount(), "Registry count after initial clear");
            using var missing = registry.Lookup(id: 999);
            AssertNull(missing, "Lookup misses an unregistered ID");

            using var cat = new Animal(name: "Tabby", sound: "Purr");
            var catId = registry.Register(cat);
            AssertEqual(0, catId, "First registration after clear returns ID 0");
            AssertEqual(1, registry.GetCount(), "Registry count after first registration");
            using var found = registry.Lookup(id: catId);
            AssertNotNull(found, "Lookup finds the first registered animal");
            AssertTrue(found!.GetSpeak().Contains("Tabby"), "Found animal speaks with the registered name");

            using var dog = new Animal(name: "Dog", sound: "Woof");
            var dogId = registry.Register(dog);
            AssertEqual(1, dogId, "Second registration returns ID 1");
            AssertEqual(2, TestLibFunctions.ProcessRegistry(registry), "Free function sees two registrations");

            registry.Clear();
            AssertEqual(0, registry.GetCount(), "Registry count after clearing both animals");
            using var cleared = registry.Lookup(id: catId);
            AssertNull(cleared, "Previously registered ID misses after clear");
        }
        finally
        {
            registry.Clear();
        }
    }

    public void TestEventHandlerCreateDefault()
    {
        using var handler = SwiftEventHandler.CreateDefault();
        AssertNotNull(handler, "Default factory returns an event handler");
        AssertFalse(handler.Fire(42), "Fire returns false with a nil callback");
        AssertNull(handler.OnComplete, "Default handler exposes a nil callback");
    }

    public void TestEventHandlerWithClosure()
    {
        using var handler = new SwiftEventHandler(label: "test", onComplete: v => v > 10);
        AssertTrue(handler.Fire(20), "Fire passes 20 to the callback and returns true");
        AssertFalse(handler.Fire(5), "Fire passes 5 to the callback and returns false");
    }

    public void TestTransformerApply()
    {
        var transformer = new Transformer(offset: 5);
        AssertEqual(5, transformer.Offset, "Transformer retains the offset passed to its constructor");
        // Apply uses a Cdecl callback wrapper and applies the offset before invoking the callback.
        AssertEqual(30, transformer.Apply(10, x => x * 2), "Apply offsets 10 by 5 before doubling");

        var chained = Transformer.Chain(x => x + 1, x => x * 3);
        AssertEqual(33, chained(10), "Returned chain adds one before tripling 10");
    }
}
