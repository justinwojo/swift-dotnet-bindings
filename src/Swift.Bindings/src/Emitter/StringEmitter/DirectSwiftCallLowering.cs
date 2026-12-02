// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

namespace BindingsGeneration;

/// <summary>
/// How a simple enum argument or result crosses a direct Swift-convention import
/// (<see cref="DirectSwiftCallLowering.ClassifySimpleEnum"/>).
/// </summary>
internal enum DirectSimpleEnumCarrier
{
    /// <summary>
    /// The C# enum's underlying integer. Right where Swift's in-memory value is the raw value at the
    /// raw type's width (an <c>@objc</c> enum, an ObjC NS_ENUM / NS_OPTIONS), and the fallback for a
    /// record that predates every layout fact. Taken <c>inout</c>, such an enum crosses as a
    /// reference to the C# value, which has Swift's layout and needs no metadata (an imported enum
    /// has none).
    /// </summary>
    UnderlyingValue,

    /// <summary>
    /// A frozen enum: its case tag, at the tag's own width (<see cref="DirectSwiftCallLowering.TagCarrierType"/>).
    /// The C# constant of a frozen enum's case is its declaration index, which is the tag.
    /// </summary>
    Tag,

    /// <summary>
    /// A non-frozen enum, whose layout is resilient outside its module: Swift takes it by address
    /// and returns it through the indirect-result register. Its value is written and read through the
    /// enum's case codec (<c>SwiftMarshal.MarshalToSwift</c> / <c>MarshalFromSwift</c>), never as the
    /// C# constant, which for a non-frozen enum is keyed by case name.
    /// </summary>
    ByAddress,

    /// <summary>
    /// A frozen enum with one case: it has no size, so Swift passes nothing for it and returns
    /// nothing. The result is the one case.
    /// </summary>
    Absent,
}

/// <summary>
/// Lowering facts for a direct Swift-convention import: the library's own entry point (an
/// <c>[Obsolete("SB0001")]</c> member) or a generated <c>@_silgen_name</c> shim, called with
/// <c>CallConvSwift</c> rather than through a <c>@_cdecl</c> wrapper or a native thunk.
/// <para>
/// The managed Swift calling convention lowers a parameter from its C# type alone. Two value kinds
/// do not cross the way their C# type suggests:
/// <list type="bullet">
/// <item><description>A simple enum's C# type is an integer enum, but Swift passes a frozen one as its
/// tag (often one byte, whose upper bits a returning callee leaves unspecified on x86_64), a
/// non-frozen one by address, and a one-case frozen one not at all
/// (<see cref="ClassifySimpleEnum"/>).</description></item>
/// <item><description>A bare <c>Any</c> (and a marker-only existential such as <c>any Sendable</c>) is
/// the opaque existential, which Swift always passes by address and returns through the indirect-result
/// register. Its four-word container would otherwise cross in registers
/// (<see cref="PassesOpaqueExistentialByAddress"/>).</description></item>
/// </list>
/// Verified against <c>swiftc -emit-ir</c> on arm64 and x86_64: a non-frozen enum is <c>ptr</c> in
/// and <c>sret</c> out, a frozen three-case enum <c>i8</c> both ways, a one-case frozen enum is
/// dropped as an argument and returns <c>void</c>, an <c>inout</c> enum of any kind is <c>ptr</c>,
/// and <c>Any</c> / <c>any Sendable</c> are <c>ptr</c> in and <c>sret</c> out.
/// </para>
/// </summary>
internal static class DirectSwiftCallLowering
{
    /// <summary>
    /// True when the member is called through a direct Swift-convention import. Async members
    /// always go through their own bridge, never this arm.
    /// </summary>
    public static bool IsDirectSwiftCall(MethodEnvironment env)
        => !env.MethodDecl.IsAsync
           && WrapperValidation.GetCallingConvention(env.MethodDecl) == PInvokeCallingConvention.Swift;

    /// <summary>True for a simple (no-payload) enum record.</summary>
    public static bool IsSimpleEnum(TypeRecord record)
        => record.Kind == TypeRecordKind.Enum && record.Flags.HasFlag(TypeRecordFlags.SimpleEnum);

    /// <summary>
    /// How a simple enum crosses a direct Swift-convention import. An <c>inout</c> argument is
    /// always an address: of the C# value itself for an enum stored as its raw value (its bits are
    /// Swift's), otherwise of a buffer written and read through the enum's metadata.
    /// </summary>
    public static DirectSimpleEnumCarrier ClassifySimpleEnum(TypeRecord record, bool isInOut = false)
    {
        if (record.Flags.HasFlag(TypeRecordFlags.OptionSet) || SimpleEnumCrossing.CrossesAsRawValue(record))
            return DirectSimpleEnumCarrier.UnderlyingValue;
        if (isInOut)
            return DirectSimpleEnumCarrier.ByAddress;
        if (!record.Flags.HasFlag(TypeRecordFlags.Frozen))
            return DirectSimpleEnumCarrier.ByAddress;
        if (IsZeroSizeFrozenSimpleEnum(record))
            return DirectSimpleEnumCarrier.Absent;
        return TagCarrierType(record) != null ? DirectSimpleEnumCarrier.Tag : DirectSimpleEnumCarrier.UnderlyingValue;
    }

    /// <summary>
    /// The unsigned C# type a frozen simple enum's tag crosses as: its in-memory size, measured
    /// (<see cref="TypeRecord.InlineSize"/>) or derived from its case count when the record predates
    /// the measurement. Null when neither is known.
    /// </summary>
    public static string? TagCarrierType(TypeRecord record)
    {
        var size = record.InlineSize ?? TagSizeFromCaseCount(DeclaredCaseCount(record));
        return size switch
        {
            1 => "byte",
            2 => "ushort",
            4 => "uint",
            _ => null,
        };
    }

    /// <summary>
    /// True for a frozen simple enum that stores its case tag and has exactly one case: it has no
    /// size, so Swift passes nothing for it, returns nothing for it, and a register-per-argument model
    /// (the native thunk) must not count it.
    /// </summary>
    public static bool IsZeroSizeFrozenSimpleEnum(TypeRecord record)
    {
        if (!IsSimpleEnum(record) || !record.Flags.HasFlag(TypeRecordFlags.Frozen))
            return false;
        if (record.Flags.HasFlag(TypeRecordFlags.OptionSet) || SimpleEnumCrossing.CrossesAsRawValue(record))
            return false;
        return record.InlineSize.HasValue
            ? record.InlineSize.Value == 0
            : DeclaredCaseCount(record) == 1;
    }

    /// <summary>
    /// True when a simple enum argument of a direct Swift-convention import crosses as the address
    /// of a buffer holding its Swift value (the <c>CdeclFrozenStruct</c> carrier).
    /// </summary>
    public static bool PassesSimpleEnumByAddress(ArgumentDecl arg, MethodEnvironment env)
        => IsDirectSwiftCall(env)
           && env.TypeDatabase.TryGetTypeRecord(arg.SwiftTypeSpec, out var record)
           && IsSimpleEnum(record)
           && ClassifySimpleEnum(record, arg.IsInOut) == DirectSimpleEnumCarrier.ByAddress;

    /// <summary>
    /// How a simple enum result of a direct Swift-convention import comes back, or null when the
    /// result is not a simple enum or the member is not on that arm.
    /// </summary>
    public static DirectSimpleEnumCarrier? ClassifySimpleEnumResult(MethodEnvironment env)
    {
        if (!IsDirectSwiftCall(env) || env.MethodDecl.IsConstructor)
            return null;
        var returnArg = env.MethodDecl.CSSignature.First();
        if (returnArg.IsGeneric || returnArg.SwiftTypeSpec is not NamedTypeSpec)
            return null;
        if (!env.TypeDatabase.TryGetTypeRecord(returnArg.SwiftTypeSpec, out var record) || !IsSimpleEnum(record))
            return null;
        return ClassifySimpleEnum(record);
    }

    /// <summary>
    /// True when an existential argument of a direct Swift-convention import is the opaque
    /// existential (no witness table: <c>Any</c>, or markers only), which Swift takes by address.
    /// An <c>inout</c> one already crosses as a reference to its container.
    /// </summary>
    public static bool PassesOpaqueExistentialByAddress(ArgumentDecl arg, ProtocolListTypeSpec protocolList, MethodEnvironment env)
        => !arg.IsInOut
           && IsDirectSwiftCall(env)
           && ExistentialHandler.IsZeroWitnessExistential(protocolList, env.TypeDatabase);

    /// <summary>
    /// True when the result of a direct Swift-convention import is the opaque existential, which
    /// Swift returns through the indirect-result register.
    /// </summary>
    public static bool ReturnsOpaqueExistentialIndirectly(MethodEnvironment env)
    {
        if (!IsDirectSwiftCall(env) || env.MethodDecl.IsConstructor)
            return false;
        var returnSpec = env.MethodDecl.CSSignature.First().SwiftTypeSpec;
        return env.ExistentialHandler.IsExistential(returnSpec)
               && env.ExistentialHandler.ToProtocolListTypeSpec(returnSpec) is { } protocolList
               && env.ExistentialHandler.IsSupportedExistential(protocolList)
               && ExistentialHandler.IsZeroWitnessExistential(protocolList, env.TypeDatabase);
    }

    private static int DeclaredCaseCount(TypeRecord record)
        => record.CrossingSlotCount > 0 ? record.CrossingSlotCount : record.CaseTagCount;

    // A no-payload enum's tag is the fewest whole bytes that number its cases.
    private static int? TagSizeFromCaseCount(int caseCount) => caseCount switch
    {
        <= 0 => null,
        1 => 0,
        <= 1 << 8 => 1,
        <= 1 << 16 => 2,
        _ => 4,
    };
}
