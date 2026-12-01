// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using Swift.Runtime;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Generics;

/// <summary>
/// Concrete specializations of a generic method whose type parameter only its result and a
/// defaulted metatype argument name. See
/// <c>BindingTests/Sources/SwiftBindingsTestLib/Generics/ResultOnlySpecializations.swift</c>.
///
/// <para><c>read&lt;T: SheetCellDecodable&gt;(_ type: T.Type = T.self, at:) -&gt; T</c> leaves the
/// metatype out of every specialization, so under the Swift name each would project to
/// <c>Read(nint)</c>; C# cannot overload on the result, and all but one used to disappear. Each is now
/// named by its conformer: a struct, a class and an enum with payloads each get their own member,
/// calling their own Swift specialization. <c>SheetLevel</c> projects as a plain C# enum, which the
/// lane cannot return, so it has no member and is reached through a non-generic one.</para>
/// </summary>
public class ResultOnlySpecializationTests : TestBase
{
    public ResultOnlySpecializationTests(TestResults results) : base(results) { }

    public void TestStructConformerSpecialization()
    {
        using var reader = new SheetColumnReader();
        using var measure = reader.ReadSwiftBindingsTestLibSheetMeasure((nint)0);
        AssertEqual(2.5, measure.Value, "read(at: 0) as SheetMeasure");
        AssertEqual("measure 2.5", measure.SheetSummary, "the struct reads back through its own witness");
    }

    public void TestClassConformerSpecialization()
    {
        using var reader = new SheetColumnReader();
        using var tag = reader.ReadSwiftBindingsTestLibSheetTag((nint)1);
        AssertEqual("urgent", tag.Text, "read(at: 1) as SheetTag");
        AssertEqual("tag urgent", tag.SheetSummary, "the class reads back through its own witness");
    }

    public void TestPayloadEnumConformerSpecialization()
    {
        using var reader = new SheetColumnReader();
        using (var count = reader.ReadSwiftBindingsTestLibSheetReading((nint)2))
        {
            AssertEqual(7, count.CountOrMinusOne, "read(at: 2) as SheetReading is .count(7)");
            AssertEqual("count 7", count.SheetSummary, "the count case reads back through its own witness");
        }
        using (var notTaken = reader.ReadSwiftBindingsTestLibSheetReading((nint)3))
        {
            AssertEqual(-1, notTaken.CountOrMinusOne, "read(at: 3) as SheetReading is .notTaken");
            AssertEqual("not taken: skipped", notTaken.SheetSummary, "the payload case keeps its payload");
        }
    }

    public void TestEachSpecializationDecodesTheSameColumnItsOwnWay()
    {
        // The same column through two members: each runs its own conformer's decoder, so neither can
        // be the other's specialization under a shared name.
        using var reader = new SheetColumnReader();
        using var measure = reader.ReadSwiftBindingsTestLibSheetMeasure((nint)2);
        using var reading = reader.ReadSwiftBindingsTestLibSheetReading((nint)2);
        AssertEqual(7.0, measure.Value, "column 2 as SheetMeasure");
        AssertEqual(7, reading.CountOrMinusOne, "column 2 as SheetReading");
    }

    public void TestSpecializationsPropagateSwiftErrors()
    {
        using var reader = new SheetColumnReader();
        AssertReadError(() => reader.ReadSwiftBindingsTestLibSheetMeasure((nint)1).Dispose(),
            SheetDecodeError.Malformed, "a text column read as a SheetMeasure");
        AssertReadError(() => reader.ReadSwiftBindingsTestLibSheetTag((nint)9).Dispose(),
            SheetDecodeError.ColumnOutOfRange, "an index out of range read as a SheetTag");
        AssertReadError(() => reader.ReadSwiftBindingsTestLibSheetReading((nint)9).Dispose(),
            SheetDecodeError.ColumnOutOfRange, "an index out of range read as a SheetReading");

        void AssertReadError(Action read, SheetDecodeError expected, string what)
        {
            try
            {
                read();
                AssertTrue(false, $"{what} should throw");
            }
            catch (SwiftException<SheetDecodeError> ex)
            {
                AssertEqual(expected, ex.Error, $"{what} throws {expected}");
            }
        }
    }

    public void TestConformerWithoutASpecializationIsReachedThroughItsOwnMember()
    {
        using var reader = new SheetColumnReader();
        AssertEqual("level high", reader.LevelSummary((nint)4), "read(SheetLevel.self, at: 4) inside Swift");
    }
}
