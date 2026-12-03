// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using Swift;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Generics;

/// <summary>
/// Runtime regression for CSM admission of <c>Swift.String</c> parameters on
/// parent-only methods — sibling of <see cref="PatParentOnlyMethodsTests"/>
/// (sync) and <see cref="PatParentAsyncMethodsTests"/> (async).
/// <para>
/// <c>TaggedBag&lt;Item: Tagger&gt;</c> declares three sync instance methods
/// — <c>tag(_:)</c>, <c>tagWithBonus(_:bonus:)</c>, <c>length()</c> — plus
/// one async instance method <c>measure(_:)</c>. Every admission-gated method
/// takes at least one <c>Swift.String</c> parameter (the canonical
/// <c>Utf8Slice</c> ABI category). Before the admission lift, the CSM
/// engine's <c>AreNonGenericParamsCompatible</c> predicate and its sync /
/// async sibling allowlists only accepted <c>Primitive</c>, <c>ObjCHandle</c>,
/// and <c>PayloadHandle</c>; <c>Utf8Slice</c> was rejected and these methods
/// fell back to the BoundGenericsHandler path that crashes Mono JIT on
/// <c>GenericContainer.count()/tagBytes()</c>.
/// </para>
/// <para>
/// After the lift, each closed conformer (<c>StringTagger</c>,
/// <c>IntTagger</c>) gets its own static extension class with a proper
/// <c>@_cdecl</c> wrapper that consumes the <c>SBW_Utf8Slice</c> argument
/// directly. The tests assert the methods emit at all, round-trip the
/// string-length witness through <c>self_</c> mutation, mix <c>Utf8Slice</c>
/// with <c>Primitive</c> in a single signature, span sync and async bridges,
/// and stay independent across conformers.
/// </para>
/// </summary>
public class PatParentStringMethodsTests : TestBase
{
    public PatParentStringMethodsTests(TestResults results) : base(results) { }

    public void TestTaggedBagStringTagger_TagWithStringParamRoundTrips()
    {
        // Tag uses Utf8Slice alone. TagWithBonus crosses the same bridge with an additional Int32
        // and returns the computed length while also mutating self.
        using var bag = Functions.MakeTaggedBagStringTagger();
        AssertEqual(0, bag.GetLength(), "StringTagger default length");

        using var hello = new SwiftString("hello");
        bag.Tag(hello);
        AssertEqual(5, bag.GetLength(), "StringTagger length after Tag(hello)");
        using var hi = new SwiftString("hi");
        bag.Tag(hi);
        AssertEqual(2, bag.GetLength(), "StringTagger length after Tag(hi)");

        using var abc = new SwiftString("abc");
        AssertEqual(13, bag.TagWithBonus(abc, 10), "StringTagger TagWithBonus(abc, 10) result");
        AssertEqual(13, bag.GetLength(), "StringTagger length after TagWithBonus(abc, 10)");
        using var helloWorld = new SwiftString("hello world");
        AssertEqual(12, bag.TagWithBonus(helloWorld, 1), "StringTagger TagWithBonus(hello world, 1) result");
        AssertEqual(12, bag.GetLength(), "StringTagger length after TagWithBonus(hello world, 1)");
    }

    public void TestTaggedBagIntTagger_SecondConformerAdmitsUtf8SliceIndependently()
    {
        // Cross-conformer admission: IntTagger is the second hint-resolved
        // conformer of Tagger and gets its own TaggedBagIntTaggerCsmExtensions
        // class. The Utf8Slice param admission must hold for both conformers,
        // not just StringTagger — confirms the allowlist is structural (it
        // depends on the param's ABI category) and not coincidentally
        // gated on the conformer's own associated-type shape.
        using var bag = Functions.MakeTaggedBagIntTagger();
        AssertEqual(0, bag.GetLength(), "IntTagger bag default length is 0");
        bag.Tag(new SwiftString("test"));
        AssertEqual(4, bag.GetLength(), "IntTagger bag length after Tag(\"test\") is 4");
        var ret = bag.TagWithBonus(new SwiftString("ok"), 100);
        AssertEqual(102, ret, "IntTagger TagWithBonus(\"ok\", 100) returns 102");
        AssertEqual(102, bag.GetLength(), "IntTagger length after TagWithBonus is 102");
    }

    public void TestTaggedBag_CrossConformerInstancesAreIndependent()
    {
        // Different closed conformers — different extension classes — must
        // not alias each other on the Utf8Slice path. Mutating one closed
        // instantiation through a String arg must not perturb the other.
        using var s = Functions.MakeTaggedBagStringTagger();
        using var i = Functions.MakeTaggedBagIntTagger();
        s.Tag(new SwiftString("alpha"));
        i.Tag(new SwiftString("beta-gamma"));
        AssertEqual(5, s.GetLength(), "StringTagger bag retains 5 independently");
        AssertEqual(10, i.GetLength(), "IntTagger bag retains 10 independently");
    }

    public async Task TestTaggedBagStringTagger_MeasureAsyncWithUtf8SlicePassthrough()
    {
        // Exercise the shared Utf8Slice admission rule for both per-conformer async wrappers.
        {
            using var stringBag = Functions.MakeTaggedBagStringTagger();
            using var ascii = new SwiftString("async-utf8");
            var stringLength = await WithTimeout(stringBag.MeasureAsync(ascii), DefaultAsyncTimeout);
            AssertEqual((nint)10, (nint)stringLength, "StringTagger MeasureAsync(async-utf8)");
        }

        {
            using var intBag = Functions.MakeTaggedBagIntTagger();
            using var hi = new SwiftString("hi");
            var intLength = await WithTimeout(intBag.MeasureAsync(hi), DefaultAsyncTimeout);
            AssertEqual((nint)2, (nint)intLength, "IntTagger MeasureAsync(hi)");
        }
    }
}
