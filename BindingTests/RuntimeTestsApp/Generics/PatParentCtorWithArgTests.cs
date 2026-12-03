// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Generics;

/// <summary>
/// Runtime regression for the parent-generic constructor-with-args CSM path.
/// <para>
/// <c>KeyedBag&lt;Item: KeyTag&gt;</c> declares two non-throwing <c>init</c>s
/// whose only parameters are concrete (non-generic) Swift types — a single
/// <c>Swift.String</c> arg and the <c>String + Int32</c> mixed pair.
/// </para>
/// <para>
/// The CSM emitter routes parent-generic non-throwing ctors through
/// <c>TryEmitConcreteOverload</c> as static factories on the per-conformer
/// <c>{Type}{Conformer}CsmExtensions</c> partial class, named
/// <c>From{Conformer}(<i>concrete args</i>)</c>. Each factory dispatches to a
/// dedicated <c>SBW_CSM_..._init_*</c> <c>@_cdecl</c> wrapper with no
/// PAT-witness metadata — the same closed-form ABI as the existing zero-arg
/// factories (<c>FromStringTagger()</c>, <c>FromStringCubby()</c>). These
/// tests lock that emission contract: both conformers, both arities, plus
/// witness reads via <c>length()</c> to prove ctor args actually landed in
/// the per-conformer-specialized payload.
/// </para>
/// </summary>
public class PatParentCtorWithArgTests : TestBase
{
    public PatParentCtorWithArgTests(TestResults results) : base(results) { }

    public void TestKeyedBagStringKeyTag_SingleArgCtorFactoryRoundTrips()
    {
        // Both closed factory overloads dispatch through SBW_CSM_..._init_*.
        // Length witnesses the string and, for the mixed String + Int32 route, the bonus.
        using var single = KeyedBagStringKeyTagCsmExtensions.FromStringKeyTag("alpha");
        AssertEqual(5, single.GetLength(), "FromStringKeyTag(\"alpha\") seedLength is 5");

        using var withBonus = KeyedBagStringKeyTagCsmExtensions.FromStringKeyTag("alpha", 7);
        AssertEqual(12, withBonus.GetLength(), "FromStringKeyTag(\"alpha\", 7) length is 12");
    }

    public void TestKeyedBagIntKeyTag_SecondConformerEmitsIndependently()
    {
        // Per-closed-conformer CSM emission: IntKeyTag must produce its own
        // KeyedBagIntKeyTagCsmExtensions class with the same factory shape,
        // independently of the StringKeyTag specialization. Each closed
        // conformer's ctor must dispatch to its own @_cdecl wrapper.
        using var bag = KeyedBagIntKeyTagCsmExtensions.FromIntKeyTag("beta", 4);
        AssertEqual(8, bag.GetLength(), "FromIntKeyTag(\"beta\", 4) length() is 8");
    }

    public void TestKeyedBag_CrossConformerInstancesAreIndependent()
    {
        // Two different closed conformers must not alias each other; the
        // separate CSM extension classes must produce instances with
        // independent backing storage. Catches a regression where two
        // conformers' factories could share a stale specialization payload.
        using var s = KeyedBagStringKeyTagCsmExtensions.FromStringKeyTag("xx", 1);
        using var i = KeyedBagIntKeyTagCsmExtensions.FromIntKeyTag("yyyy", 2);
        AssertEqual(3, s.GetLength(), "StringKeyTag bag length() is 3");
        AssertEqual(6, i.GetLength(), "IntKeyTag bag length() is 6");
    }

    public void TestKeyedBag_MultipleInstancesPerConformerAreInstanceLocal()
    {
        // Two instances of the same closed conformer must not share state —
        // each FromStringKeyTag() must allocate its own payload through the
        // CSM ctor wrapper, not return aliased storage.
        using var a = KeyedBagStringKeyTagCsmExtensions.FromStringKeyTag("abc");
        using var b = KeyedBagStringKeyTagCsmExtensions.FromStringKeyTag("longer");
        AssertEqual(3, a.GetLength(), "Instance A length() is 3");
        AssertEqual(6, b.GetLength(), "Instance B length() is 6");
    }
}
