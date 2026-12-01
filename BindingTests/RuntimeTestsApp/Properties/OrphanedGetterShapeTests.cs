// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Properties;

/// <summary>
/// Regression coverage for Issue #33 — orphaned getter wrappers.
/// Reporter evidence: a class with Optional&lt;String&gt;,
/// Optional&lt;NonFrozenStruct&gt; and Array&lt;NonFrozenStruct&gt; getters on a non-frozen struct
/// emitted the private getter P/Invoke but dropped the public property body.
///
/// These three shapes — all on <c>OrphanedGetterParent</c> — exercise the same
/// <c>@_cdecl</c> property-wrapper code path that silently dropped in the reporter's build.
/// The tests assert the getters return the expected values (not that a property *exists*,
/// because a missing property would fail to compile — so compile-time success is itself
/// part of the regression).
/// </summary>
public class OrphanedGetterShapeTests : TestBase
{
    public OrphanedGetterShapeTests(TestResults results) : base(results) { }

    public void TestOptionalGetterShapes()
    {
        // OptionalStringGetter_Some
        {
            using var parent = TestLibFunctions.MakeOrphanedGetterParent(
                text: "hello",
                metadataId: -1,
                metadataLabel: "",
                elementCount: 0);
            AssertEqual("hello", parent.Text, "Optional<String> getter — Some");
        }

        // OptionalStringGetter_Nil
        {
            using var parent = TestLibFunctions.MakeOrphanedGetterParent(
                text: null,
                metadataId: -1,
                metadataLabel: "",
                elementCount: 0);
            AssertEqual(null, parent.Text, "Optional<String> getter — nil");
        }

        // OptionalStructGetter_Some
        {
            using var parent = TestLibFunctions.MakeOrphanedGetterParent(
                text: null,
                metadataId: 7,
                metadataLabel: "seven",
                elementCount: 0);
            using var metadata = parent.Metadata;
            AssertNotNull(metadata, "Optional<NonFrozenStruct> getter — Some");
            AssertEqual(7, metadata!.Id, "Optional struct, some: metadata.id");
            AssertEqual("seven", metadata!.Label.ToString(), "Optional struct, some: metadata.label");
        }

        // OptionalStructGetter_Nil
        {
            using var parent = TestLibFunctions.MakeOrphanedGetterParent(
                text: null,
                metadataId: -1,
                metadataLabel: "",
                elementCount: 0);
            using var metadata = parent.Metadata;
            AssertEqual(null, metadata, "Optional<NonFrozenStruct> getter — nil");
        }
    }

    /// <summary>
    /// Reads Swift-created arrays and checks the constructor's managed-to-Swift array path.
    /// The constructor once packed <c>IEnumerable&lt;OrphanedGetterElement&gt;</c> as
    /// one handle per slot. Swift reads an array of non-frozen struct values, so each
    /// slot must carry the element's marshalled value bytes. Reading back IDs and labels
    /// verifies the slot layout across several elements and for a single element. The
    /// empty input exercises the constructor's zero-element path.
    /// </summary>
    public void TestArrayGetterShapes()
    {
        // ArrayOfStructGetter_NonEmpty
        {
            using var parent = TestLibFunctions.MakeOrphanedGetterParent(
                text: null,
                metadataId: -1,
                metadataLabel: "",
                elementCount: 3);
            var elements = parent.Elements;
            AssertEqual(3, elements.Count, "Array<NonFrozenStruct> getter — count");
            AssertEqual(0, elements[0].Id, "Swift-created nonempty array: elements[0].id");
            AssertEqual("e0", elements[0].Label.ToString(), "Swift-created nonempty array: elements[0].label");
            AssertEqual(2, elements[2].Id, "Swift-created nonempty array: elements[2].id");
            AssertEqual("e2", elements[2].Label.ToString(), "Swift-created nonempty array: elements[2].label");
        }

        // ArrayOfStructGetter_Empty
        {
            using var parent = TestLibFunctions.MakeOrphanedGetterParent(
                text: null,
                metadataId: -1,
                metadataLabel: "",
                elementCount: 0);
            var elements = parent.Elements;
            AssertEqual(0, elements.Count, "Array<NonFrozenStruct> getter — empty");
        }

        // ArrayOfNonFrozenStruct_ConstructorRoundTrip
        {
            using var elem0 = new OrphanedGetterElement(10, "alpha");
            using var elem1 = new OrphanedGetterElement(20, "beta");
            using var elem2 = new OrphanedGetterElement(30, "gamma");

            using var parent = new OrphanedGetterParent(
                text: null,
                metadata: null,
                elements: new[] { elem0, elem1, elem2 });

            var elements = parent.Elements;
            AssertEqual(3, elements.Count,
                "Multi-element constructor: round-trip count");
            AssertEqual(10, elements[0].Id, "Multi-element constructor: elements[0].id round-trips by value");
            AssertEqual("alpha", elements[0].Label.ToString(),
                "Multi-element constructor: elements[0].label round-trips by value");
            AssertEqual(20, elements[1].Id, "Multi-element constructor: elements[1].id round-trips by value");
            AssertEqual("beta", elements[1].Label.ToString(),
                "Multi-element constructor: elements[1].label round-trips by value");
            AssertEqual(30, elements[2].Id, "Multi-element constructor: elements[2].id round-trips by value");
            AssertEqual("gamma", elements[2].Label.ToString(),
                "Multi-element constructor: elements[2].label round-trips by value");
        }

        // ArrayOfNonFrozenStruct_SingleElement
        {
            // Check the slot layout without relying on array growth or multi-slot copies.
            using var only = new OrphanedGetterElement(99, "solo");
            using var parent = new OrphanedGetterParent(
                text: null,
                metadata: null,
                elements: new[] { only });

            var elements = parent.Elements;
            AssertEqual(1, elements.Count, "Single-element constructor: round-trip count");
            AssertEqual(99, elements[0].Id, "Single-element constructor: element id round-trips by value");
            AssertEqual("solo", elements[0].Label.ToString(), "Single-element constructor: element label round-trips by value");
        }

        // ArrayOfNonFrozenStruct_EmptyConstructorRoundTrip
        {
            // An empty input takes the append fast path without marshalling an element.
            using var parent = new OrphanedGetterParent(
                text: null,
                metadata: null,
                elements: System.Array.Empty<OrphanedGetterElement>());

            var elements = parent.Elements;
            AssertEqual(0, elements.Count,
                "Empty constructor input: round-trip count");
        }
    }

}
