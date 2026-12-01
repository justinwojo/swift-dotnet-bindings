// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System.Runtime.CompilerServices;
using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Marshalling;

/// <summary>
/// <c>TryGet&lt;Case&gt;</c> on an <c>indirect</c> case. The enum holds a reference to a heap box and
/// the payload lives in the box, so the reader has to project the box and copy the payload out;
/// reading the enum's own memory hands back the box pointer as the payload. Covers a resilient enum
/// with per-case markers, the same shapes <c>@frozen</c>, and a whole-enum <c>indirect</c>, with
/// scalar, string, array, self-typed, multi-value and class payloads, plus the inline case beside
/// them, and payloads whose type the generator does not spell: an error existential, an Objective-C
/// class, an optional of one, and a generic parameter. The class payload is counted by <see cref="LifetimeTracker"/>: a box reference the reader
/// takes and never releases keeps the payload alive.
/// </summary>
public class IndirectCasePayloadTests : TestBase
{
    private const int Rounds = 40;
    private const int Reads = 3;

    public IndirectCasePayloadTests(TestResults results) : base(results) { }

    public void TestResilientIndirectScalarStringAndArrayPayloads()
    {
        using (var number = TestLibFunctions.MakeIndirectCaseNumber(4242))
        {
            AssertEqual(IndirectCasePayload.CaseTag.Number, number.Tag, "number case tag");
            AssertTrue(number.TryGetNumber(out var n), "TryGetNumber on .number");
            AssertEqual(4242L, (long)n, "indirect Int payload");
            AssertFalse(number.TryGetText(out _), "TryGetText on .number");
        }

        using (var text = TestLibFunctions.MakeIndirectCaseText("boxed text payload, long enough to live out of line"))
        {
            AssertTrue(text.TryGetText(out var s), "TryGetText on .text");
            AssertEqual("boxed text payload, long enough to live out of line", s, "indirect String payload");
        }

        using (var list = TestLibFunctions.MakeIndirectCaseList(5))
        {
            AssertTrue(list.TryGetList(out var values), "TryGetList on .list");
            try
            {
                AssertEqual(5, values!.Count, "indirect [Int] payload count");
                for (int i = 0; i < values.Count; i++)
                    AssertEqual((long)(i * 7 + 1), (long)values[i], $"indirect [Int] payload element {i}");
            }
            finally
            {
                (values as IDisposable)?.Dispose();
            }
        }

        using (var inline = TestLibFunctions.MakeIndirectCaseInline(77))
        {
            AssertTrue(inline.TryGetInline(out var n), "TryGetInline on .inline");
            AssertEqual(77L, (long)n, "inline payload beside indirect cases");
        }
    }

    public void TestResilientIndirectSelfTypedAndTuplePayloads()
    {
        using (var nested = TestLibFunctions.MakeIndirectCaseNested(9))
        {
            AssertTrue(nested.TryGetNested(out var inner), "TryGetNested on .nested");
            using (inner)
            {
                AssertEqual(IndirectCasePayload.CaseTag.Number, inner!.Tag, "self-typed payload case");
                AssertTrue(inner.TryGetNumber(out var n), "TryGetNumber on the nested payload");
                AssertEqual(9L, (long)n, "self-typed payload value");
            }
        }

        using (var pair = TestLibFunctions.MakeIndirectCasePair(31, "thirty-one, as a string long enough to allocate"))
        {
            AssertTrue(pair.TryGetPair(out var n, out var s), "TryGetPair on .pair");
            AssertEqual(31L, (long)n, "indirect tuple Int element");
            AssertEqual("thirty-one, as a string long enough to allocate", s, "indirect tuple String element");
        }
    }

    public void TestResilientIndirectCaseBuiltInCSharpReadsBack()
    {
        using var built = IndirectCasePayload.Number(512);
        AssertEqual("number 512", TestLibFunctions.DescribeIndirectCase(built), "Swift reads the C#-built indirect case");
        AssertTrue(built.TryGetNumber(out var n), "TryGetNumber on the C#-built case");
        AssertEqual(512L, (long)n, "C#-built indirect payload reads back");
    }

    public void TestFrozenIndirectScalarStringAndArrayPayloads()
    {
        using (var number = TestLibFunctions.MakeFrozenIndirectCaseNumber(-17))
        {
            AssertEqual(FrozenIndirectCasePayload.CaseTag.Number, number.Tag, "frozen number case tag");
            AssertTrue(number.TryGetNumber(out var n), "frozen TryGetNumber");
            AssertEqual(-17L, (long)n, "frozen indirect Int payload");
        }

        using (var text = TestLibFunctions.MakeFrozenIndirectCaseText("frozen boxed text payload, long enough to live out of line"))
        {
            AssertTrue(text.TryGetText(out var s), "frozen TryGetText");
            AssertEqual("frozen boxed text payload, long enough to live out of line", s, "frozen indirect String payload");
        }

        using (var list = TestLibFunctions.MakeFrozenIndirectCaseList(3))
        {
            AssertTrue(list.TryGetList(out var values), "frozen TryGetList");
            try
            {
                AssertEqual(3, values!.Count, "frozen indirect [Int] payload count");
                for (int i = 0; i < values.Count; i++)
                    AssertEqual((long)(i * 7 + 1), (long)values[i], $"frozen indirect [Int] payload element {i}");
            }
            finally
            {
                (values as IDisposable)?.Dispose();
            }
        }

        using (var inline = TestLibFunctions.MakeFrozenIndirectCaseInline(5))
        {
            AssertTrue(inline.TryGetInline(out var n), "frozen TryGetInline");
            AssertEqual(5L, (long)n, "frozen inline payload beside indirect cases");
        }
    }

    public void TestFrozenIndirectSelfTypedAndTuplePayloads()
    {
        using (var nested = TestLibFunctions.MakeFrozenIndirectCaseNested(12))
        {
            AssertTrue(nested.TryGetNested(out var inner), "frozen TryGetNested");
            using (inner)
            {
                AssertTrue(inner!.TryGetNumber(out var n), "frozen nested TryGetNumber");
                AssertEqual(12L, (long)n, "frozen self-typed payload value");
            }
        }

        using (var pair = TestLibFunctions.MakeFrozenIndirectCasePair(64, "sixty-four, as a string long enough to allocate"))
        {
            AssertTrue(pair.TryGetPair(out var n, out var s), "frozen TryGetPair");
            AssertEqual(64L, (long)n, "frozen indirect tuple Int element");
            AssertEqual("sixty-four, as a string long enough to allocate", s, "frozen indirect tuple String element");
        }

        using var built = FrozenIndirectCasePayload.Text("built in C#");
        AssertEqual("text built in C#", TestLibFunctions.DescribeFrozenIndirectCase(built), "Swift reads the C#-built frozen indirect case");
        AssertTrue(built.TryGetText(out var t), "TryGetText on the C#-built frozen case");
        AssertEqual("built in C#", t, "C#-built frozen indirect payload reads back");
    }

    public void TestIndirectEnumPayloads()
    {
        using (var literal = TestLibFunctions.MakeIndirectExpressionLiteral(21))
        {
            AssertTrue(literal.TryGetLiteral(out var n), "TryGetLiteral");
            AssertEqual(21L, (long)n, "indirect-enum Int payload");
        }

        using (var label = TestLibFunctions.MakeIndirectExpressionLabel("a label long enough to live out of line"))
        {
            AssertTrue(label.TryGetLabel(out var s), "TryGetLabel");
            AssertEqual("a label long enough to live out of line", s, "indirect-enum String payload");
        }

        using (var sum = TestLibFunctions.MakeIndirectExpressionSum(2, 40))
        {
            AssertEqual(42L, (long)TestLibFunctions.EvaluateIndirectExpression(sum), "Swift evaluates the expression");
            AssertTrue(sum.TryGetAdd(out var lhs, out var rhs), "TryGetAdd");
            using (lhs)
            using (rhs)
            {
                AssertTrue(lhs!.TryGetLiteral(out var l), "lhs is a literal");
                AssertTrue(rhs!.TryGetLiteral(out var r), "rhs is a literal");
                AssertEqual(2L, (long)l, "indirect-enum self-typed tuple element 0");
                AssertEqual(40L, (long)r, "indirect-enum self-typed tuple element 1");
            }
        }
    }

    private static void Drain()
    {
        for (int i = 0; i < 6; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            Foundation.NSRunLoop.Current.RunUntil((Foundation.NSDate)Foundation.NSDate.Now.AddSeconds(0.02));
        }
    }

    private void RunProbe(string shape, Func<int> churn)
    {
        Drain();
        LifetimeTracker.Reset();

        var mismatches = LifetimeTracker.RunIsolated(churn);
        Drain();

        AssertEqual(0, mismatches, $"{shape}: every read returns the boxed payload");
        LifetimeTracker.AssertNoLeaks($"{shape}: TryGet must release the box reference it copied");
    }

    public void TestIndirectReferencePayloadsCopyTheTypeSwiftBoxed()
    {
        using (var failure = TestLibFunctions.MakeIndirectReferenceFailure(31))
        {
            AssertTrue(failure.TryGetFailure(out var error), "TryGetFailure on .failure");
            using (error)
                AssertEqual(31L, (long)TestLibFunctions.IndirectPayloadFailureCode(error!), "Swift reads the indirect error payload");
            AssertFalse(failure.TryGetObject(out _), "TryGetObject on .failure");
        }

        using (var obj = TestLibFunctions.MakeIndirectReferenceObject("boxed object"))
        {
            AssertTrue(obj.TryGetObject(out var o), "TryGetObject on .object");
            AssertEqual("boxed object", o!.ToString(), "indirect NSObject payload");
        }

        using (var some = TestLibFunctions.MakeIndirectReferenceOptionalObject("boxed optional"))
        {
            AssertTrue(some.TryGetOptionalObject(out var o), "TryGetOptionalObject on .optionalObject(some)");
            AssertEqual("boxed optional", o?.ToString(), "indirect NSObject? payload");
        }

        using (var none = TestLibFunctions.MakeIndirectReferenceOptionalObject(null))
        {
            AssertTrue(none.TryGetOptionalObject(out var o), "TryGetOptionalObject on .optionalObject(nil)");
            AssertTrue(o is null, "indirect NSObject? nil payload");
        }
    }

    public void TestIndirectGenericPayloadsCopyTheInstantiatedType()
    {
        using (var boxed = TestLibFunctions.MakeIndirectGenericBoxedText("generic boxed text, long enough to live out of line"))
        {
            AssertTrue(boxed.TryGetBoxed(out var text), "TryGetBoxed on .boxed");
            using (text)
                AssertEqual("generic boxed text, long enough to live out of line", text!.ToString(), "indirect generic String payload");
        }

        using (var pair = TestLibFunctions.MakeIndirectGenericPairNumbers(-5, 9000))
        {
            AssertTrue(pair.TryGetPair(out var first, out var second), "TryGetPair on .pair");
            AssertEqual(-5L, (long)first, "indirect generic tuple element 0");
            AssertEqual(9000L, (long)second, "indirect generic tuple element 1");
        }
    }

    public void TestResilientIndirectClassPayloadReadIsBalanced() => RunProbe("resilient indirect TrackedRef", ReadResilientTracked);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ReadResilientTracked()
    {
        int mismatches = 0;
        for (int i = 0; i < Rounds; i++)
        {
            using var value = TestLibFunctions.MakeIndirectCaseTracked(i);
            for (int r = 0; r < Reads; r++)
            {
                if (!value.TryGetTracked(out var tracked) || tracked is null || tracked.Tag != i)
                    mismatches++;
                tracked?.Dispose();
            }
        }
        return mismatches;
    }

    public void TestFrozenIndirectClassPayloadReadIsBalanced() => RunProbe("frozen indirect TrackedRef", ReadFrozenTracked);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ReadFrozenTracked()
    {
        int mismatches = 0;
        for (int i = 0; i < Rounds; i++)
        {
            using var value = TestLibFunctions.MakeFrozenIndirectCaseTracked(i);
            for (int r = 0; r < Reads; r++)
            {
                if (!value.TryGetTracked(out var tracked) || tracked is null || tracked.Tag != i)
                    mismatches++;
                tracked?.Dispose();
            }
        }
        return mismatches;
    }

    public void TestIndirectEnumClassPayloadReadIsBalanced() => RunProbe("indirect-enum TrackedRef", ReadExpressionTracked);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ReadExpressionTracked()
    {
        int mismatches = 0;
        for (int i = 0; i < Rounds; i++)
        {
            using var value = TestLibFunctions.MakeIndirectExpressionTracked(i);
            for (int r = 0; r < Reads; r++)
            {
                if (!value.TryGetTracked(out var tracked) || tracked is null || tracked.Tag != i)
                    mismatches++;
                tracked?.Dispose();
            }
        }
        return mismatches;
    }
}
