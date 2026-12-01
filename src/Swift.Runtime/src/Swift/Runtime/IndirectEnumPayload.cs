// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text;

namespace Swift.Runtime;

/// <summary>
/// Reads the payload of an <c>indirect</c> enum case. Such a case (and every payload case of an
/// <c>indirect enum</c>) stores one reference to a heap box in the enum's memory, and the payload
/// lives in the box; the enum's own bytes are never the payload.
/// </summary>
public static unsafe class IndirectEnumPayload
{
    // TypeContextDescriptor: Flags, Parent, Name, AccessFunction, Fields (each 32 bits).
    private const int FieldsOffset = 16;
    // FieldDescriptor: MangledTypeName, Superclass (relative), Kind (16), FieldRecordSize (16), NumFields (32).
    private const int FieldRecordSizeOffset = 10;
    private const int NumFieldsOffset = 12;
    private const int FieldRecordsOffset = 16;
    // FieldRecord: Flags, MangledTypeName (relative), FieldName (relative).
    private const uint IsIndirectCase = 0x1;
    private const uint ContextKindMask = 0x1F;
    private const uint ContextKindEnum = 18;
    private const uint ContextIsGeneric = 0x80;
    // A value type's generic arguments follow its kind and description words.
    private const int ValueTypeGenericArgumentOffset = 2;

    private static readonly ConcurrentDictionary<(IntPtr Enum, uint Tag), IntPtr> s_payloadMetadata = new();

    /// <summary>
    /// The type metadata of the payload an indirect case of <paramref name="enumMetadata"/> boxes,
    /// read from the enum's own reflection records: the exact type Swift stores, whatever its
    /// representation (an existential, an Objective-C class, a tuple for several values).
    /// </summary>
    /// <param name="enumMetadata">The enum's metadata (for a generic enum, of its instantiation).</param>
    /// <param name="tag">
    /// The case's tag in the running library. The enum's records list its cases in tag order, so the
    /// tag finds the record even in a module built without reflection names.
    /// </param>
    /// <param name="caseName">The case's Swift name, checked against the record when it carries one.</param>
    /// <exception cref="InvalidOperationException">
    /// The metadata is not an enum's, the enum has no reflection record for an indirect case at that
    /// tag, or its payload type cannot be resolved.
    /// </exception>
    public static TypeMetadata GetPayloadMetadata(TypeMetadata enumMetadata, uint tag, string caseName)
    {
        ArgumentNullException.ThrowIfNull(caseName);
        if (!enumMetadata.IsValid || enumMetadata.Kind != TypeMetadataKind.Enum)
            throw new InvalidOperationException($"The metadata given for the case '{caseName}' is not an enum's; it has no box to read.");
        var handle = s_payloadMetadata.GetOrAdd((enumMetadata.Handle, tag), static (key, name) => ResolvePayloadMetadata(key.Enum, key.Tag, name), caseName);
        return TypeMetadata.FromHandle(handle);
    }

    /// <summary>
    /// Copies the boxed payload of a projected indirect case into <paramref name="destination"/> and
    /// releases the box reference the projected value held.
    /// </summary>
    /// <param name="projectedEnum">
    /// An owned copy of the enum after <c>DestructiveProjectEnumData</c>: its first word is the box
    /// reference, at +1. This call consumes that reference.
    /// </param>
    /// <param name="destination">
    /// Uninitialized memory of at least <paramref name="payloadMetadata"/>'s size, which receives an
    /// owned (+1) copy of the payload.
    /// </param>
    /// <param name="payloadMetadata">The metadata of the case's payload type, from <see cref="GetPayloadMetadata"/>.</param>
    public static void TakeFromBox(void* projectedEnum, void* destination, TypeMetadata payloadMetadata)
    {
        var box = *(IntPtr*)projectedEnum;
        try
        {
            payloadMetadata.ValueWitnessTable->InitializeWithCopy(destination, (void*)swift_projectBox(box), payloadMetadata);
        }
        finally
        {
            swift_release(box);
        }
    }

    private static IntPtr ResolvePayloadMetadata(IntPtr enumMetadata, uint tag, string caseName)
    {
        var descriptor = ((byte**)enumMetadata)[1];
        var flags = *(uint*)descriptor;
        if ((flags & ContextKindMask) != ContextKindEnum)
            throw new InvalidOperationException($"The metadata at 0x{enumMetadata:X} does not describe an enum; its case '{caseName}' has no box to read.");
        var fields = RelativeTarget(descriptor + FieldsOffset);
        if (fields == null)
            throw new InvalidOperationException(
                $"The enum has no reflection records (its module was built without reflection metadata), so the payload type of its indirect case '{caseName}' is unknown.");

        var recordSize = *(ushort*)(fields + FieldRecordSizeOffset);
        var count = *(uint*)(fields + NumFieldsOffset);
        if (tag >= count)
            throw new InvalidOperationException($"The enum has {count} case records, none at the tag {tag} of its case '{caseName}'.");
        var record = fields + FieldRecordsOffset + tag * recordSize;
        var name = RelativeTarget(record + 8);
        if (name != null && !NameEquals(name, caseName))
            throw new InvalidOperationException($"The enum's case record at the tag {tag} is not its case '{caseName}'.");
        if ((*(uint*)record & IsIndirectCase) == 0)
            throw new InvalidOperationException($"The enum's case '{caseName}' is not indirect; its payload is not boxed.");
        var mangled = RelativeTarget(record + 4);
        var genericArgs = (flags & ContextIsGeneric) != 0 ? (void**)enumMetadata + ValueTypeGenericArgumentOffset : null;
        var payload = mangled == null
            ? IntPtr.Zero
            : swift_getTypeByMangledNameInContext(mangled, MangledNameLength(mangled), descriptor, genericArgs);
        if (payload == IntPtr.Zero)
            throw new InvalidOperationException($"The payload type of the enum's indirect case '{caseName}' cannot be resolved from its reflection records.");
        return payload;
    }

    private static byte* RelativeTarget(byte* field)
    {
        var offset = *(int*)field;
        return offset == 0 ? null : field + offset;
    }

    private static bool NameEquals(byte* name, string expected)
    {
        var length = 0;
        while (name[length] != 0)
            length++;
        return Encoding.UTF8.GetString(name, length) == expected;
    }

    /// <summary>
    /// The length of a mangled name that may embed symbolic references, whose operand bytes can be
    /// zero: 0x01–0x17 take a 32-bit relative offset, 0x18–0x1F a pointer.
    /// </summary>
    private static nuint MangledNameLength(byte* name)
    {
        var end = name;
        while (*end != 0)
        {
            var b = *end;
            end += b switch
            {
                >= 0x01 and <= 0x17 => 1 + sizeof(int),
                >= 0x18 and <= 0x1F => 1 + IntPtr.Size,
                _ => 1,
            };
        }
        return (nuint)(end - name);
    }

    [DllImport(KnownLibraries.SwiftCore, EntryPoint = "swift_projectBox")]
    private static extern IntPtr swift_projectBox(IntPtr heapObject);

    // Not [SuppressGCTransition]: the last release of a box destroys its payload, whose deinit can
    // call back into managed code.
    [DllImport(KnownLibraries.SwiftCore, CallingConvention = CallingConvention.Cdecl)]
    private static extern void swift_release(IntPtr heapObject);

    // Declared with the Swift calling convention, but four pointer-sized arguments and a pointer
    // result travel in the same registers under the C convention on arm64 and x86-64.
    [DllImport(KnownLibraries.SwiftCore, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr swift_getTypeByMangledNameInContext(byte* typeNameStart, nuint typeNameLength, byte* context, void** genericArgs);
}
