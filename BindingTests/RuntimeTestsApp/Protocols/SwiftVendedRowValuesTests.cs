// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using Swift.Runtime;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Protocols;

/// <summary>
/// Reading Swift-vended <c>any P</c> values of a protocol C# cannot implement, and calling the
/// concrete specializations of a generic decoder beside a more constrained twin. See
/// <c>BindingTests/Sources/SwiftBindingsTestLib/Protocols/SwiftVendedRowValues.swift</c>.
///
/// <para><c>VendedCellConvertible</c> has a static requirement, so no reverse-dispatch carrier can
/// witness it. Before the fix its proxy was suppressed with the carrier, and both row subscripts
/// and <c>values()</c> were <c>NotSupportedException</c> stubs (SB0006). A value Swift hands out
/// carries its own witness table, so the forward-only proxy reads it.</para>
///
/// <para>The decoders take the type as a defaulted <c>T.Type = T.self</c> argument. A
/// specialization leaves it out, the call reached the <c>VendedCellConvertible &amp;
/// VendedFastDecodable</c> twin as well, and every specialization was refused. The general decoder
/// now spells the bound type (<c>VendedTimestamp.self</c>), which the twin cannot take. The general
/// decoder's <c>VendedFlag</c> specialization stays refused: Swift calls the fast path for it, and
/// the fast path's own <c>VendedFlag</c> specialization binds. With the metatype left out the two
/// specializations differ only in their result, so each is named by its conformer
/// (<c>DecodeSwiftBindingsTestLibVendedTimestamp</c>, <c>DecodeSwiftBindingsTestLibVendedFlag</c>)
/// rather than one of them taking <c>Decode(nint)</c> and the other disappearing.</para>
///
/// <para>The general decoder also binds as <c>Decode&lt;T&gt;(nint)</c>, and <c>VendedFlag</c>
/// satisfies its constraint, so <c>Decode&lt;VendedFlag&gt;</c> compiles. It calls the general
/// decoder, as a Swift caller generic over <c>T</c> would. C# cannot repeat the choice Swift makes
/// for a caller that names <c>VendedFlag</c>, which picks the fast path: the binding declares that
/// one as <c>DecodeSwiftBindingsTestLibVendedFlag</c>. The two return the same flag for an integer
/// column and differ only where the library's decoders do: on a real column, where the general one
/// throws and the fast one reads off.</para>
/// </summary>
public class SwiftVendedRowValuesTests : TestBase
{
    public SwiftVendedRowValuesTests(TestResults results) : base(results) { }

    public void TestIndexerByPositionReadsEveryKind()
    {
        using var row = new VendedRow();
        AssertEqual(6, row.ColumnCount, "ColumnCount");

        var id = row[(nint)0];
        using (id as IDisposable)
        {
            AssertNotNull(id, "row[0] projects the existential");
            AssertEqual("integer", id!.VendedKind, "row[0].VendedKind");
            using var cell = id.VendedCell;
            AssertEqual(42, cell.IntegerValue, "row[0] integer value");
            AssertFalse(cell.IsNull, "row[0] is not null");
        }

        var ratio = row[(nint)1];
        using (ratio as IDisposable)
        {
            AssertNotNull(ratio, "row[1] projects the existential");
            AssertEqual("real", ratio!.VendedKind, "row[1].VendedKind");
            using var cell = ratio.VendedCell;
            AssertEqual(2.5, cell.RealValue, "row[1] real value");
        }

        var name = row[(nint)2];
        using (name as IDisposable)
        {
            AssertNotNull(name, "row[2] projects the existential");
            AssertEqual("text", name!.VendedKind, "row[2].VendedKind");
            using var cell = name.VendedCell;
            AssertEqual("vended", cell.TextValue, "row[2] text value");
        }
    }

    public void TestIndexerByColumnNameReadsTheDateLikeValue()
    {
        using var row = new VendedRow();
        var created = row["created"];
        using (created as IDisposable)
        {
            AssertNotNull(created, "row[\"created\"] projects the existential");
            AssertEqual("timestamp", created!.VendedKind, "row[\"created\"].VendedKind");
            using var cell = created.VendedCell;
            AssertEqual(1_700_000_000.5, cell.RealValue, "row[\"created\"] seconds since 1970");
        }

        var enabled = row["enabled"];
        using (enabled as IDisposable)
        {
            AssertNotNull(enabled, "row[\"enabled\"] projects the existential");
            AssertEqual("flag", enabled!.VendedKind, "row[\"enabled\"].VendedKind");
            using var cell = enabled.VendedCell;
            AssertEqual(1, cell.IntegerValue, "row[\"enabled\"] stored as 1");
        }
    }

    public void TestNullAndMissingColumnsReadAsNull()
    {
        using var row = new VendedRow();
        AssertNull(row["note"], "a NULL column reads as null");
        AssertNull(row["missing"], "an unknown column name reads as null");
        AssertNull(row[(nint)99], "an index out of range reads as null");
    }

    public void TestValuesReadsEveryNonNullColumnInOrder()
    {
        using var row = new VendedRow();
        var values = row.GetValues();
        try
        {
            AssertEqual(5, values.Count, "five non-NULL columns");
            string[] expected = ["integer", "real", "text", "timestamp", "flag"];
            for (int i = 0; i < expected.Length; i++)
            {
                // Each element read makes a fresh proxy: read it once and dispose it.
                var value = values[i];
                using (value as IDisposable)
                    AssertEqual(expected[i], value.VendedKind, $"values[{i}].VendedKind");
            }
        }
        finally
        {
            (values as IDisposable)?.Dispose();
        }
    }

    public void TestGeneralDecodeSpecializationForTheDateLikeType()
    {
        // Pinned with `VendedTimestamp.self`: the fast twin cannot take it.
        using var row = new VendedRow();
        using var created = row.DecodeSwiftBindingsTestLibVendedTimestamp((nint)3);
        AssertEqual(1_700_000_000.5, created.SecondsSince1970, "decode(atIndex: 3) as VendedTimestamp");
    }

    public void TestFastDecodeSpecializationForTheFlag()
    {
        // The fast twin's specialization: same C# parameters as the timestamp one, its own name.
        using var row = new VendedRow();
        using var enabled = row.DecodeSwiftBindingsTestLibVendedFlag((nint)4);
        AssertTrue(enabled.IsOn, "decode(atIndex: 4) as VendedFlag");
        AssertEqual("flag", enabled.VendedKind, "the flag reads back through its own witness");

        // A real column tells the two decoders apart: the general one throws typeMismatch, the fast
        // one Swift picks for a VendedFlag reads it as off.
        using var fromReal = row.DecodeSwiftBindingsTestLibVendedFlag((nint)3);
        AssertTrue(!fromReal.IsOn, "decode(atIndex: 3) as VendedFlag runs the fast decoder");
    }

    public void TestGenericDecodeOfTheFlagRunsTheGeneralDecoder()
    {
        using var row = new VendedRow();
        using var enabled = row.Decode<VendedFlag>((nint)4);
        AssertTrue(enabled.IsOn, "Decode<VendedFlag>(4) reads the integer column as the fast path does");

        try
        {
            row.Decode<VendedFlag>((nint)3).Dispose();
            AssertTrue(false, "Decode<VendedFlag>(3) should throw: the general decoder refuses a real column");
        }
        catch (SwiftException<VendedRowError> ex)
        {
            AssertEqual(VendedRowError.TypeMismatch, ex.Error, "Decode<VendedFlag>(3) throws typeMismatch");
        }
    }

    public void TestDecodeSpecializationPropagatesSwiftErrors()
    {
        using var row = new VendedRow();
        AssertDecodeError(5, VendedRowError.ColumnOutOfRange, "a NULL column");
        AssertDecodeError(0, VendedRowError.TypeMismatch, "an integer column read as a timestamp");

        void AssertDecodeError(nint index, VendedRowError expected, string what)
        {
            try
            {
                row.DecodeSwiftBindingsTestLibVendedTimestamp(index).Dispose();
                AssertTrue(false, $"{what} should throw");
            }
            catch (SwiftException<VendedRowError> ex)
            {
                AssertEqual(expected, ex.Error, $"{what} throws {expected}");
            }
        }
    }
}
