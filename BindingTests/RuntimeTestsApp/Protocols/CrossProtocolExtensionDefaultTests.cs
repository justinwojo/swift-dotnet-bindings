// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;
using SwiftBindingsTestLibDependency;

namespace RuntimeTestsApp.Protocols;

/// <summary>
/// End-to-end gate for a protocol requirement satisfied by a default declared in a constrained
/// extension of a DIFFERENT protocol — <c>extension P where Self : Q { ... }</c>.
///
/// The default's member is spelled on <c>P</c>, which does not inherit <c>Q</c>, so attributing it
/// to the extended protocol alone left <c>Q</c>'s requirement looking unsatisfiable. It was emitted
/// as an abstract C# interface member, and the two conformers that rely on the default failed in
/// the two different ways that gap produces: one still inherited the requirement through an
/// umbrella protocol and did not compile, the other silently lost the conformance altogether.
///
/// Both halves assert the conformance survived and that Swift still dispatches through it —
/// referencing these types as their interfaces is what proves the C# side kept them.
/// </summary>
public class CrossProtocolExtensionDefaultTests : TestBase
{
    public CrossProtocolExtensionDefaultTests(TestResults results) : base(results) { }

    /// <summary>
    /// The dependency emits the requirement before the downstream conformer reveals its default.
    /// </summary>
    public void TestDependencyModuleConstrainedDefaultSatisfiesRequirement()
    {
        using var row = new DefaultedRow();
        ISectionTagging tagging = row;
        AssertNotNull(tagging, "DefaultedRow keeps the dependency's ISectionTagging conformance");
        AssertEqual(7, SwiftBindingsTestLibDependency.Functions.ReadSectionTag(tagging),
            "DefaultedRow satisfies the Swift witness through the constrained extension");
    }

    private sealed class RowWithSectionTag : ITaggedRow
    {
        public int ModelLabel => 1;
        public int RowIndex => 2;
        public int SectionTag => 9;
    }

    private sealed class RowOmitsSectionTag : ITaggedRow
    {
        public int ModelLabel => 1;
        public int RowIndex => 2;
    }

    /// <summary>
    /// A C# implementation of the umbrella reaches the dependency's requirement through a witness
    /// this module's wrapper writes, and that witness calls C# for it unconditionally. One that
    /// implements the member answers; one that leaves it to the dependency interface's default body
    /// is refused before Swift holds it, rather than failing inside the Swift callback.
    /// </summary>
    public void TestDependencyDefaultOmittedByAChildImplementationIsRefusedWhenWrapped()
    {
        AssertEqual(902, SwiftBindingsTestLib.Functions.ReadTaggedRow(new RowWithSectionTag()),
            "Swift read the implemented dependency requirement through the umbrella");
        AssertThrows<NotSupportedException>(() => SwiftBindingsTestLib.Functions.ReadTaggedRow(new RowOmitsSectionTag()),
            "an implementation omitting the dependency's defaulted requirement is refused before Swift calls it");
    }

    /// <summary>
    /// Mirror image: the extension is declared in the main module but extends a DEPENDENCY
    /// protocol, which classified it as a foreign-type extension and kept it out of this module's
    /// protocol-extension defaults entirely.
    /// </summary>
    public void TestForeignExtensionConstrainedDefaultSatisfiesLocalRequirement()
    {
        using var row = new DefaultedHeightRow();

        IRowHeighting heighting = row;
        var height = SwiftBindingsTestLib.Functions.ReadRowHeight(heighting);

        AssertEqual(44, height,
            "Default from an extension of a dependency protocol answered the local protocol's requirement");
    }

    /// <summary>
    /// A conformer with a real member of its own must keep winning over the default. Its presence
    /// is also what holds the fix honest: it keeps the phantom-default detector inert, so the
    /// requirement is only covered by the attribution under test.
    /// </summary>
    public void TestExplicitMemberStillOverridesTheExtensionDefault()
    {
        using var row = new ExplicitHeightRow();

        var height = SwiftBindingsTestLib.Functions.ReadRowHeight(row);

        AssertEqual(88, height,
            "Conformer's own member answered instead of the constrained-extension default");
    }
}
