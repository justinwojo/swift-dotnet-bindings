// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System.Collections.Concurrent;
using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Swift.Runtime;

/// <summary>
/// Reads and writes one simple Swift enum in Swift memory by case identity. A binding registers
/// one for each simple enum whose C# constants are not its in-memory tags
/// (<see cref="SimpleEnumCaseCodecs.Register"/>): its constants count the cases its interface
/// publishes, while the running binary may hold more cases, or other ones, in another order. The
/// codec's functions live in the binding's Swift wrapper and switch on the case, so they are right
/// whatever the binary's layout is.
/// </summary>
/// <remarks>
/// Values are the C# constants widened to <see cref="long"/>, including the unnamed value Swift
/// hands out for a case the binding does not name. Destinations are uninitialized Swift memory of
/// the enum's (or its Optional's) size.
/// </remarks>
public interface ISimpleEnumCaseCodec
{
    /// <summary>The C# constant of the enum value at <paramref name="source"/>.</summary>
    long Load(IntPtr source);

    /// <summary>
    /// Initializes <paramref name="destination"/> with the case <paramref name="value"/> names;
    /// false, writing nothing, when it names none.
    /// </summary>
    bool Store(long value, IntPtr destination);

    /// <summary>
    /// Reads the <c>Optional</c> of the enum at <paramref name="source"/>: false for <c>nil</c>,
    /// otherwise true with the case's C# constant in <paramref name="value"/>.
    /// </summary>
    bool LoadOptional(IntPtr source, out long value);

    /// <summary>
    /// Initializes the <c>Optional</c> of the enum at <paramref name="destination"/>: <c>nil</c>
    /// when <paramref name="hasValue"/> is false, otherwise the case <paramref name="value"/>
    /// names. False, writing nothing, when it names none.
    /// </summary>
    bool StoreOptional(bool hasValue, long value, IntPtr destination);
}

/// <summary>
/// The case codecs of simple enums (<see cref="ISimpleEnumCaseCodec"/>), registered by each
/// binding's module initializer beside the enum's metadata. Every runtime site that moves such an
/// enum through Swift memory (container elements, tuple elements, slots, <see cref="SwiftOptional{T}"/>
/// payloads) asks here first; an enum with no codec keeps reading its in-memory tag as its constant.
/// </summary>
public static class SimpleEnumCaseCodecs
{
    private static readonly ConcurrentDictionary<Type, ISimpleEnumCaseCodec> s_codecs = new();

    /// <summary>
    /// Enums this thread saw miss after running their owning module's initializer, so a later miss
    /// answers at once instead of running it again: most enums have no codec, and this lookup runs
    /// for each value moved through Swift memory. It is read only after <see cref="s_codecs"/>, so it
    /// never hides a registered codec. It is per thread because a lookup made from inside the
    /// initializer, on the thread running it, returns before the initializer has finished: a shared
    /// entry recorded then would let another thread skip waiting for the codec that initializer is
    /// about to register.
    /// </summary>
    [ThreadStatic]
    private static HashSet<Type>? t_initializedWithoutCodec;

    /// <summary>Registers the case codec of the C# enum <paramref name="enumType"/>. The first registration wins.</summary>
    public static void Register(Type enumType, ISimpleEnumCaseCodec codec)
    {
        ArgumentNullException.ThrowIfNull(enumType);
        ArgumentNullException.ThrowIfNull(codec);
        if (!enumType.IsEnum)
            throw new ArgumentException($"{enumType} is not an enum.", nameof(enumType));
        s_codecs.TryAdd(enumType, codec);
    }

    /// <summary>
    /// The case codec registered for <paramref name="enumType"/>, if any. The binding registers it
    /// from its module initializer, which may not have run when another module first moves the enum
    /// (<see cref="OwningModuleInitializers"/>); a miss runs it and looks again.
    /// </summary>
    public static bool TryGet(Type enumType, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out ISimpleEnumCaseCodec? codec)
    {
        if (s_codecs.TryGetValue(enumType, out codec))
            return true;
        if (t_initializedWithoutCodec?.Contains(enumType) == true)
            return false;
        OwningModuleInitializers.Run(enumType);
        if (s_codecs.TryGetValue(enumType, out codec))
            return true;
        (t_initializedWithoutCodec ??= new()).Add(enumType);
        return false;
    }

    /// <summary>
    /// Returns <paramref name="value"/> when it names a case of its Swift enum; throws
    /// <see cref="ArgumentOutOfRangeException"/> naming the type and the value otherwise. A C# enum
    /// value is a bare integer, so <c>default</c>, a cast or a deserializer can produce one that names
    /// no case, and Swift, handed it, has no case to turn it into and stops the process. Generated
    /// bindings pass every value of an enum crossing by case identity through here on its way to
    /// Swift. The enum's case codec decides (<see cref="ISimpleEnumCaseCodec.Store"/>), so a case
    /// the binding has no constant for, one a newer binary added, passes; each value it accepts is
    /// remembered, so a value is asked about once per process. An enum with no codec, or whose
    /// metadata does not resolve, passes unchecked, and Swift still refuses an invalid value.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static TEnum RequireCase<TEnum>(TEnum value) where TEnum : struct, Enum
    {
        if (AcceptedValues<TEnum>.Values.ContainsKey(value))
            return value;
        if (!TryGet(typeof(TEnum), out var codec))
            return value;
        var scalar = ToInt64(value);
        if (!NamesCase<TEnum>(codec, scalar))
            throw new ArgumentOutOfRangeException(nameof(value), value,
                $"{typeof(TEnum).Name} value {scalar} names no case of the Swift enum.");
        AcceptedValues<TEnum>.Values.TryAdd(value, 0);
        return value;
    }

    /// <summary>The values of <typeparamref name="TEnum"/> <see cref="RequireCase"/> found to name a case.</summary>
    private static class AcceptedValues<TEnum> where TEnum : struct, Enum
    {
        internal static readonly ConcurrentDictionary<TEnum, byte> Values = new();
    }

    /// <summary>
    /// Whether <paramref name="value"/> names a case: the codec builds the case in a temporary of the
    /// enum's size, which is then destroyed (should the binary give the enum a payload case).
    /// </summary>
    private static unsafe bool NamesCase<TEnum>(ISimpleEnumCaseCodec codec, long value)
    {
        if (!TypeMetadata.TryGetTypeMetadata<TEnum>(out var resolved) || !resolved.Value.IsValid)
            return true;
        var metadata = resolved.Value;
        var temp = NativeMemory.Alloc((nuint)Math.Max(checked((int)metadata.Size), 1));
        try
        {
            if (!codec.Store(value, (IntPtr)temp))
                return false;
            metadata.ValueWitnessTable->Destroy(temp, metadata);
            return true;
        }
        finally
        {
            NativeMemory.Free(temp);
        }
    }

    /// <summary>The C# enum value of a constant widened to <see cref="long"/> (truncated to the underlying width).</summary>
    internal static object ToEnum(Type enumType, long value) => Enum.ToObject(enumType, value);

    /// <summary>A C# enum value widened to <see cref="long"/>, as the codec takes it.</summary>
    internal static long ToInt64(object value)
        => Enum.GetUnderlyingType(value.GetType()) == typeof(ulong)
            ? unchecked((long)Convert.ToUInt64(value))
            : Convert.ToInt64(value);

    /// <summary>Initializes <paramref name="destination"/> with <paramref name="value"/>, refusing a value that names no case.</summary>
    internal static void StoreOrThrow(ISimpleEnumCaseCodec codec, object value, IntPtr destination)
    {
        if (!codec.Store(ToInt64(value), destination))
            throw new ArgumentOutOfRangeException(nameof(value), value,
                $"{value.GetType().Name} value {value} names no case of the Swift enum.");
    }
}
