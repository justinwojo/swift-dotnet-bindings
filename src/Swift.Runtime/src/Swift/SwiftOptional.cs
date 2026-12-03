// Copyright (c) Microsoft Corporation.
// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Swift.Runtime;
using Swift.Runtime.InteropServices;

[assembly: InternalsVisibleTo("Swift.Bindings.Unit.Tests")]

namespace Swift;

/// <summary>
/// Defines the possible cases for an optional type
/// </summary>
public enum SwiftOptionalCases : uint
{
    Some,
    None,
}

/// <summary>
/// Represents a Swift Optional type
/// </summary>
public class SwiftOptional<T> : ISwiftObject, ISwiftStruct, IDisposable
{
    // The Optional's size, kept once resolved. Type initialization resolves it where it can (on
    // NativeAOT that is also what registers this instantiation's payload and metadata factories),
    // but a failure is not kept: a type initializer that throws leaves the type unusable for the
    // rest of the process, and a second touch of it asserts inside Mono, while T's metadata can
    // become available later, for one when the module initializer that registers it runs. Zero
    // means unresolved (a zero-sized Optional, of an uninhabited type, is resolved again on each
    // use, which is merely uncached).
    static nuint s_payloadSize = TryResolvePayloadSize();

    static nuint PayloadSize
    {
        get
        {
            var size = Volatile.Read(ref s_payloadSize);
            if (size != 0)
                return size;
            size = SwiftObjectHelper<SwiftOptional<T>>.GetTypeMetadata().Size;
            Volatile.Write(ref s_payloadSize, size);
            return size;
        }
    }

    static nuint TryResolvePayloadSize()
    {
        try
        {
            return SwiftObjectHelper<SwiftOptional<T>>.GetTypeMetadata().Size;
        }
        catch (Exception)
        {
            // Unresolved for now: the first use resolves it again and throws the cause there.
            return 0;
        }
    }

    // The native buffer is read back as a whole machine word via `PayloadBuffer<IntPtr>`
    // (an 8-byte load on 64-bit). A sub-word Optional payload (e.g. Optional<Bool> = 1 byte)
    // would let that 8-byte load run 7 bytes past a `PayloadSize`-sized allocation — a heap
    // over-read / UB. Always allocate at least one machine word so the word-sized
    // read stays in bounds; the meaningful payload still occupies only the first `PayloadSize`
    // bytes and the zeroed tail keeps the word-load value-correct for small payloads.
    static nuint BufferAllocSize => PayloadSize > (nuint)IntPtr.Size ? PayloadSize : (nuint)IntPtr.Size;

    /// <summary>
    /// Returns the tag byte offset for the Optional discriminator, or -1 if the type uses
    /// extra inhabitants (no separate tag byte).
    ///
    /// When Optional&lt;T&gt;.Size &gt; T.Size, the Optional uses an appended tag byte at offset T.Size.
    /// Tag byte values: 0 = Some, 1 = None.
    ///
    /// When Optional&lt;T&gt;.Size == T.Size, the type has extra inhabitants (e.g., classes where nil
    /// pointer encodes None) and the VWT must be used.
    ///
    /// Generalizes the blittable primitive fast path to cover all types without extra
    /// inhabitants, including complex enums and non-frozen structs.
    /// </summary>
    internal static int GetTagByteOffset()
    {
        // Blittable primitive fast path — these offsets are known at compile time and
        // avoid the metadata lookup cost for the common case.
        var blittableOffset = GetBlittablePrimitiveTagOffset();
        if (blittableOffset >= 0)
            return blittableOffset;

        // General case: compare Optional<T>.Size vs T.Size.
        // If Optional is larger, the tag byte is at offset T.Size.
        var optionalSize = (int)PayloadSize;
        var innerSize = (int)TypeMetadata.GetTypeMetadataOrThrow<T>().Size;
        if (optionalSize > innerSize)
            return innerSize;

        // Extra-inhabitant type (class, string, etc.) — no tag byte, must use VWT.
        return -1;
    }

    private SwiftSafeHandle<SwiftOptional<T>> _payload;
    // 0 = live, 1 = disposed. Dispose and DisposeAfterConsumption claim the release with one atomic
    // exchange: they release the buffer two different ways (destroy and free, or free only), so
    // both running would free it twice.
    private int _disposeState;
    private bool _disposed => Volatile.Read(ref _disposeState) != 0;

    /// <summary>
    /// Gets the safe handle to the underlying Swift payload
    /// </summary>
    public SwiftSafeHandle<SwiftOptional<T>> Payload
    {
        get { ThrowIfDisposed(); return _payload; }
    }

    /// <summary>
    /// Gets a PayloadBuffer for use in PInvoke calls
    /// </summary>
    public unsafe PayloadBuffer<IntPtr> PayloadBuffer
    {
        get
        {
            ThrowIfDisposed();
            // PayloadBuffer<IntPtr> performs a whole-word (8-byte) load. It is only valid when the
            // Optional payload fits in one machine word; larger payloads must go through
            // DangerousGetHandle(). The buffer itself is always allocated to at least one word
            // (BufferAllocSize), so this word-load never over-reads the allocation.
            Debug.Assert(PayloadSize <= (nuint)IntPtr.Size,
                $"SwiftOptional<{typeof(T).Name}> payload size ({PayloadSize}) exceeds IntPtr size ({IntPtr.Size}). " +
                "Use DangerousGetHandle() instead of PayloadBuffer for large Optional types.");
            return new PayloadBuffer<IntPtr>(_payload);
        }
    }

    /// <summary>
    /// Gets a PayloadBuffer typed as <typeparamref name="TCarrier"/>, for Optionals wider than one
    /// machine word crossing a direct CallConvSwift P/Invoke. The carrier collects every byte Swift
    /// passes; <see cref="PayloadBuffer"/>'s single-word load would drop the rest.
    /// </summary>
    /// <remarks>
    /// The size check throws rather than asserting. Its <see cref="PayloadBuffer"/> counterpart is a
    /// <c>Debug.Assert</c>, which compiles out of Release — so the truncation it describes shipped
    /// silently, returning nil for present values instead of failing. A mis-sized carrier here is
    /// the same class of defect and must not be able to reach a release build quietly.
    /// </remarks>
    public unsafe PayloadBuffer<TCarrier> GetCarrierBuffer<TCarrier>() where TCarrier : unmanaged
    {
        ThrowIfDisposed();
        var carrierSize = (nuint)sizeof(TCarrier);

        // Lower bound: a carrier smaller than the payload truncates, which is the bug being fixed.
        // Upper bound: the allocation is only BufferAllocSize, so a larger carrier reads off the
        // end of the heap block. Because BufferAllocSize is max(PayloadSize, IntPtr.Size), the
        // two bounds together pin the carrier to exactly the payload size for every Optional this
        // path serves (all of which are wider than a word).
        if (carrierSize < PayloadSize || carrierSize > BufferAllocSize)
        {
            throw new InvalidOperationException(
                $"Carrier {typeof(TCarrier).Name} is {carrierSize} bytes, which cannot represent " +
                $"SwiftOptional<{typeof(T).Name}> (payload {PayloadSize} bytes, buffer {BufferAllocSize} bytes). " +
                "The carrier must match the Optional's Swift layout exactly.");
        }

        return new PayloadBuffer<TCarrier>(_payload);
    }

    /// <summary>
    /// The <see cref="GetCarrierBuffer{TCarrier}"/> of an argument the callee takes at +1, i.e. one
    /// Swift lowers as <c>@owned</c> and destroys itself. Identical bytes; the difference is who is
    /// left owning the value afterwards.
    /// </summary>
    /// <remarks>
    /// <para>A carrier transports a bitwise copy of the payload while this <c>SwiftOptional</c> goes
    /// on owning the original, so for an ordinary <c>@guaranteed</c> (+0) argument the plain
    /// <see cref="GetCarrierBuffer{TCarrier}"/> is right: the callee borrows, and .NET still runs the
    /// value-witness Destroy at the end of the scope. A stored-property setter is not that shape.
    /// Swift lowers <c>foo.setter</c> as <c>(@owned Value, @guaranteed self) -&gt; ()</c> — the callee
    /// takes over a reference count and releases it — so leaving the Destroy in place releases the
    /// same payload twice. With a heap-backed payload (a <c>String</c> over fifteen UTF-8 bytes, an
    /// array's storage) the second release lands on a freed refcount object and crashes inside
    /// <c>swift_release</c>; a small-form String stores its bytes inline and does no refcounting at
    /// all, which is why the shape can look healthy under casual testing.</para>
    /// <para>Marking before the call rather than after is deliberate. If the call never happens the
    /// +1 is simply lost — a leak — whereas marking afterwards would leave an exception between the
    /// copy and the mark holding a payload both sides believe they own.</para>
    /// </remarks>
    public unsafe PayloadBuffer<TCarrier> GetCarrierBufferTransferring<TCarrier>() where TCarrier : unmanaged
    {
        var buffer = GetCarrierBuffer<TCarrier>();
        _payload.MarkConsumed();
        return buffer;
    }

    /// <summary>
    /// Constructs a new empty SwiftOptional with allocated native memory
    /// </summary>
    unsafe SwiftOptional()
    {
        IntPtr bufferPtr = (IntPtr)NativeMemory.AllocZeroed(BufferAllocSize);
        _payload = new SwiftSafeHandle<SwiftOptional<T>>(bufferPtr);
    }

    /// <summary>Adopts <paramref name="buffer"/>, a buffer of <c>BufferAllocSize</c> bytes holding an initialized Optional.</summary>
    unsafe SwiftOptional(IntPtr buffer, bool adopt)
    {
        Debug.Assert(adopt);
        _payload = new SwiftSafeHandle<SwiftOptional<T>>(buffer);
    }

    /// <summary>
    /// Constructs a new SwiftOptional from the given handle
    /// </summary>
    unsafe SwiftOptional(IntPtr handle)
    {
        // AllocZeroed (not Alloc): only the first `PayloadSize` bytes are copied below; the
        // zeroed tail up to `BufferAllocSize` keeps the word-sized PayloadBuffer<IntPtr> read
        // both in-bounds and value-correct for sub-word payloads.
        IntPtr bufferPtr = (IntPtr)NativeMemory.AllocZeroed(BufferAllocSize);

        // A case-identity enum holds Swift's own Optional layout: copied as Swift copies it, since
        // the binary may give the enum a payload case the binding cannot see.
        if (HasCaseCodec(out _))
        {
            CopyCaseCodecPayload((void*)handle, (void*)bufferPtr);
            _payload = new SwiftSafeHandle<SwiftOptional<T>>(bufferPtr);
            return;
        }

        // Extra-inhabitant fast path for Bool and simple C# enums.
        // VWT InitializeWithCopy may produce incorrect results on Mono iOS Simulator
        // for these extra-inhabitant-encoded types. Direct memcpy is safe because
        // these are POD types with no retained references.
        if (typeof(T) == typeof(bool) || IsSimpleEnumType())
        {
            Buffer.MemoryCopy((void*)handle, (void*)bufferPtr, (long)PayloadSize, (long)PayloadSize);
            _payload = new SwiftSafeHandle<SwiftOptional<T>>(bufferPtr);
            return;
        }

        var metadata = SwiftObjectHelper<SwiftOptional<T>>.GetTypeMetadata();

        // Optional<T> inherits T's copyability, so a ~Copyable T makes this whole Optional
        // ~Copyable and its copy witness a trap. Nothing in the C# signature can prevent that:
        // this class has no `where T` constraint, and none it could carry would express Swift's
        // implicit `T: Copyable`. The source handle stays the caller's, so there is no take to
        // substitute either — fail at the constructor the consumer called instead of aborting
        // inside the Swift runtime.
        //
        // Checked ahead of the POD tag-byte fast path below, not inside the witness arm: a
        // move-only payload built from trivial fields is non-copyable and POD at once, and the
        // memcpy arm asks no witness at all, so it would duplicate a value that permits a single
        // owner without any diagnostic.
        if (Swift.Runtime.NonCopyableValueGuard.IsNonCopyable(metadata))
        {
            global::System.Runtime.InteropServices.NativeMemory.Free((void*)bufferPtr);
            throw Swift.Runtime.NonCopyableValueGuard.CannotDuplicate(
                typeof(T).FullName ?? typeof(T).Name,
                "wrapping it in a SwiftOptional, which copies the payload out of a buffer the caller keeps");
        }

        var tagOffset = GetTagByteOffset();
        if (tagOffset >= 0 && !metadata.ValueWitnessTable->IsNonPOD)
        {
            // POD tag-byte fast path: for trivially-copyable types with an appended tag byte
            // (e.g., Optional<CGPoint>, Optional<CGRect>), use direct memcpy instead of VWT
            // InitializeWithCopy. The VWT for some Clang-imported struct Optionals copies
            // only the payload bytes without the tag byte, causing None to be read as Some.
            // Gate: IsNonPOD=false ensures the payload has no retained references that need
            // ref-counting on copy. Non-POD payloads with tag bytes (e.g., frozen structs
            // containing class references) must still use InitializeWithCopy.
            Buffer.MemoryCopy((void*)handle, (void*)bufferPtr, (long)PayloadSize, (long)PayloadSize);
        }
        else
        {
            // VWT path: handles extra-inhabitant types (classes, strings), non-POD payloads
            // with retained references, and any case where memcpy isn't safe.
            metadata.ValueWitnessTable->InitializeWithCopy((void*)bufferPtr, (void*)handle, metadata);
        }
        _payload = new SwiftSafeHandle<SwiftOptional<T>>(bufferPtr);
    }

    /// <summary>
    /// Returns the TypeMetadata for this object
    /// </summary>
    /// <returns>The TypeMetadata for this object</returns>
    IntPtr ISwiftObject.SwiftHandle
    {
        get { ThrowIfDisposed(); return _payload.DangerousGetHandle(); }
    }

    // Non-reflective borrowed-marshal finalizer suppression (Finding 56a). See ISwiftObject.SuppressPayloadFinalizer.
    void ISwiftObject.SuppressPayloadFinalizer() => global::System.GC.SuppressFinalize(_payload);

    static TypeMetadata ISwiftObject.GetTypeMetadata()
    {
        return TypeMetadata.Cache.GetOrAdd(typeof(SwiftOptional<T>), _ =>
                PInvokesForSwiftOptional._MetadataAccessor(TypeMetadataRequest.Complete, TypeMetadata.GetTypeMetadataOrThrow<T>()));
    }

    /// <summary>
    /// Creates a new SwiftOptional from a Swift payload
    /// </summary>
    static ISwiftObject ISwiftObject.NewFromPayload(IntPtr payload)
    {
        return new SwiftOptional<T>(payload);
    }

    /// <inheritdoc/>
    static PayloadConstructionSemantics ISwiftObject.PayloadConstructionSemantics
        => PayloadConstructionSemantics.Copy;

    /// <summary>
    /// Marshals this object to a Swift destination
    /// </summary>
    /// <param name="swiftDestSpan"></param>
    /// <returns></returns>
    int ISwiftObject.MarshalToSwift(ref Span<byte> swiftDestSpan)
    {
        ThrowIfDisposed();
        var metadata = SwiftObjectHelper<SwiftOptional<T>>.GetTypeMetadata();
        int size = (int)metadata.Size;

        if (HasCaseCodec(out _))
        {
            if (size > swiftDestSpan.Length)
                throw new ArgumentException($"Span size does not match type size, Expected: {size}, Actual: {swiftDestSpan.Length}");
            unsafe
            {
                fixed (void* swiftDest = swiftDestSpan)
                {
                    bool success = false;
                    _payload.DangerousAddRef(ref success);
                    try
                    {
                        CopyCaseCodecPayload((void*)_payload.DangerousGetHandle(), swiftDest);
                        return size;
                    }
                    finally
                    {
                        if (success)
                            _payload.DangerousRelease();
                    }
                }
            }
        }

        // Simple enum and Bool fast path: these use extra-inhabitant encoding and
        // are POD types. Direct memcpy is both correct and avoids VWT issues on Mono.
        if (IsSimpleEnumType() || typeof(T) == typeof(bool))
        {
            if (size > swiftDestSpan.Length)
                throw new ArgumentException($"Span size does not match type size, Expected: {size}, Actual: {swiftDestSpan.Length}");
            unsafe
            {
                fixed (void* swiftDest = swiftDestSpan)
                {
                    bool success = false;
                    _payload.DangerousAddRef(ref success);
                    try
                    {
                        Buffer.MemoryCopy((void*)_payload.DangerousGetHandle(), swiftDest, size, size);
                        return size;
                    }
                    finally
                    {
                        if (success)
                            _payload.DangerousRelease();
                    }
                }
            }
        }

        if (size > swiftDestSpan.Length)
        {
            throw new ArgumentException($"Span size does not match type size, Expected: {size}, Actual: {swiftDestSpan.Length}");
        }
        unsafe
        {
            fixed (void* swiftDest = swiftDestSpan)
            {
                // Ensure the payload is valid before making copy
                bool success = false;
                _payload.DangerousAddRef(ref success);
                try
                {
                    // This SwiftOptional keeps its payload after the marshal, so the destination
                    // span needs a second owner of the value — which a ~Copyable payload does not
                    // have. Same reasoning as the constructor above.
                    if (Swift.Runtime.NonCopyableValueGuard.IsNonCopyable(metadata))
                    {
                        throw Swift.Runtime.NonCopyableValueGuard.CannotDuplicate(
                            typeof(T).FullName ?? typeof(T).Name,
                            "marshalling a SwiftOptional to Swift, which copies the payload while this wrapper keeps its own");
                    }

                    metadata.ValueWitnessTable->InitializeWithCopy(swiftDest, (void*)_payload.DangerousGetHandle(), metadata);
                    return size;
                }
                finally
                {
                    if (success)
                        _payload.DangerousRelease();
                }
            }
        }
    }

    /// <summary>
    /// Gets the protocol conformance descriptor for the given type
    /// </summary>
    /// <typeparam name="TProtocol"></typeparam>
    /// <returns></returns>
    static ProtocolConformanceDescriptor ISwiftObject.GetProtocolConformanceDescriptor<TProtocol>()
        where TProtocol : class
    {
        // Protocol conformance for SwiftOptional is not implemented.
        // SwiftOptional wraps Swift's Optional<T> but doesn't support protocol witness lookup.
        throw new NotImplementedException();
    }

    /// <summary>
    /// Creates a new SwiftOptional holding a copy of <paramref name="value"/>, then disposes
    /// <paramref name="value"/>. For a value built only to be wrapped, such as a collection
    /// created from managed elements: <see cref="NewSome"/> stores a copy, so the original would
    /// otherwise keep its storage, and every reference that storage holds, alive until finalized.
    /// </summary>
    public static SwiftOptional<T> NewSomeConsuming(T value)
    {
        try
        {
            return NewSome(value);
        }
        finally
        {
            (value as IDisposable)?.Dispose();
        }
    }

    /// <summary>
    /// Creates a new SwiftOptional with a Some case payload
    /// </summary>
    public static unsafe SwiftOptional<T> NewSome(T value)
    {
        if (HasCaseCodec(out var someCodec))
            return NewFromCaseCodec(someCodec, hasValue: true, value);

        // One byte cannot hold every value of a simple enum's underlying type. A value no member
        // declares, whose carrier reads back as nil or as another value, would reach Swift as a
        // case the caller did not pass, so it is refused before anything is allocated. A declared
        // constant keeps the byte it always had: a raw-value enum's wrapper reads its own layout.
        bool isDeclaredSimpleEnum = IsSimpleEnumType() && Enum.IsDefined(typeof(T), value!);
        if (IsSimpleEnumType() && !isDeclaredSimpleEnum)
        {
            byte carrier = SimpleEnumCarrierByte(value);
            if (!IsSimpleEnumCarrierSome(carrier) ||
                !EqualityComparer<T>.Default.Equals(SimpleEnumFromCarrierByte(carrier), value))
            {
                throw new ArgumentOutOfRangeException(nameof(value), value,
                    $"{typeof(T).Name} value {value} names no case that crosses into Swift as an Optional.");
            }
        }

        var instance = new SwiftOptional<T>();
        bool success = false;
        instance._payload.DangerousAddRef(ref success);
        try
        {
            byte* payload = (byte*)instance._payload.DangerousGetHandle();

            // Simple enum fast path: Swift simple enums use extra-inhabitant encoding.
            // A Swift enum with N cases occupies 1 byte; values 0..N-1 are the case tags,
            // and N is the None discriminator. C# enum : int is 4 bytes, so we can't use
            // MarshalToSwift (which writes 4 bytes into a 1-byte span). Instead, write the
            // enum's integer value directly as a single byte.
            if (IsSimpleEnumType())
            {
                // A declared constant writes the byte it always did; an undeclared value passed the
                // carrier check above.
                payload[0] = isDeclaredSimpleEnum ? (byte)Convert.ToInt32(value) : SimpleEnumCarrierByte(value);
                return instance;
            }

            var metadata = SwiftObjectHelper<SwiftOptional<T>>.GetTypeMetadata();
            var innerSize = (int)TypeMetadata.GetTypeMetadataOrThrow<T>().Size;
            int spanSize = ComputePayloadSpanSize((int)metadata.Size, innerSize);
            Span<byte> payloadSpan = new Span<byte>(payload, spanSize);
            SwiftMarshal.MarshalToSwift(value, ref payloadSpan);

            // Tag byte fast path: for types without extra inhabitants (optionalSize > innerSize),
            // the tag byte at offset innerSize is already 0 (Some) from AllocZeroed.
            // Skip DestructiveInjectEnumTag which produces incorrect results on some runtimes
            // (Mono iOS Simulator) for Optional<Int32>, Optional<ComplexEnum>, etc.
            var tagOffset = GetTagByteOffset();
            if (tagOffset >= 0)
            {
                // Tag byte is already 0 (Some) from AllocZeroed — no action needed.
                return instance;
            }

            // Extra-inhabitant fast path for Bool.
            // MarshalToSwift already wrote 0 (false) or 1 (true), which IS the correct
            // Some encoding for Optional<Bool> (extra-inhabitant: 0=false, 1=true, 2+=None).
            // Skip DestructiveInjectEnumTag which may corrupt the value on Mono.
            if (typeof(T) == typeof(bool))
            {
                return instance;
            }

            // Extra-inhabitant fast path for class types.
            // Optional<Class> uses nil as the extra inhabitant: .some is the non-null pointer,
            // .none is null. MarshalToSwift already wrote the class pointer (via InitializeWithCopy),
            // so the payload is already the correct .some representation.
            // DestructiveInjectEnumTag(Some) is by definition a no-op for class optionals —
            // skip it to avoid going through the VWT (consistent with the other fast paths above).
            if (!typeof(T).IsValueType
                && typeof(ISwiftObject).IsAssignableFrom(typeof(T)))
            {
                var elementMetadata = TypeMetadata.GetTypeMetadataOrThrow<T>();
                if (elementMetadata.Kind == TypeMetadataKind.Class)
                {
                    return instance;
                }
            }

            metadata.ValueWitnessTable->DestructiveInjectEnumTag(payload, (uint)SwiftOptionalCases.Some, metadata);
            return instance;
        }
        finally
        {
            if (success)
                instance._payload.DangerousRelease();
        }
    }

    /// <summary>
    /// Creates a new SwiftOptional with no payload
    /// </summary>
    public static unsafe SwiftOptional<T> NewNone()
    {
        if (HasCaseCodec(out var noneCodec))
            return NewFromCaseCodec(noneCodec, hasValue: false, default!);

        var instance = new SwiftOptional<T>();
        bool success = false;
        instance._payload.DangerousAddRef(ref success);
        try
        {
            byte* payload = (byte*)instance._payload.DangerousGetHandle();

            // Simple enum fast path: Swift simple enums use extra-inhabitant encoding.
            // The None discriminator is the case count (e.g., 4 for a 4-case enum).
            if (IsSimpleEnumType())
            {
                payload[0] = (byte)SimpleEnumCaseCount();
                return instance;
            }

            // Tag byte fast path: for types without extra inhabitants (optionalSize > innerSize),
            // write the None tag byte (1) directly at offset innerSize instead of using VWT
            // DestructiveInjectEnumTag, which produces incorrect results on some runtimes
            // (Mono iOS Simulator) for Optional<Int32>, Optional<ComplexEnum>, etc.
            var tagOffset = GetTagByteOffset();
            if (tagOffset >= 0)
            {
                payload[tagOffset] = 1; // None
                return instance;
            }

            // Extra-inhabitant fast path for Bool.
            // Optional<Bool> uses 1-byte extra-inhabitant encoding: 2 = None.
            // Write directly instead of using VWT DestructiveInjectEnumTag.
            if (typeof(T) == typeof(bool))
            {
                payload[0] = 2; // None for Optional<Bool>
                return instance;
            }

            // Extra-inhabitant fast path for class types.
            // Optional<Class>.none is the null pointer — AllocZeroed already wrote 0x0.
            // Skip DestructiveInjectEnumTag to avoid the Mono VWT bug (see NewSome comment).
            if (!typeof(T).IsValueType
                && typeof(ISwiftObject).IsAssignableFrom(typeof(T)))
            {
                var elementMetadata = TypeMetadata.GetTypeMetadataOrThrow<T>();
                if (elementMetadata.Kind == TypeMetadataKind.Class)
                {
                    return instance;
                }
            }

            var metadata = SwiftObjectHelper<SwiftOptional<T>>.GetTypeMetadata();
            metadata.ValueWitnessTable->DestructiveInjectEnumTag(payload, (uint)SwiftOptionalCases.None, metadata);
            return instance;
        }
        finally
        {
            if (success)
                instance._payload.DangerousRelease();
        }
    }

    /// <summary>
    /// Computes the payload span size for NewSome marshalling.
    /// Uses the inner type's size (not Optional's size minus one) to handle
    /// extra-inhabitant types (String, Array, classes) where Optional&lt;T&gt;.Size == T.Size.
    /// </summary>
    /// <param name="optionalSize">Size of Optional&lt;T&gt; from metadata.</param>
    /// <param name="innerSize">Size of T from metadata.</param>
    /// <returns>Number of bytes to marshal for the payload.</returns>
    internal static int ComputePayloadSpanSize(int optionalSize, int innerSize)
    {
        Debug.Assert(innerSize > 0, "Inner type size must be positive");
        Debug.Assert(innerSize <= optionalSize,
            $"Inner type size ({innerSize}) exceeds Optional size ({optionalSize})");
        return innerSize;
    }

    /// <summary>
    /// Gets the case of the optional type
    /// </summary>
    public unsafe SwiftOptionalCases Case
    {
        get
        {
            ThrowIfDisposed();
            bool success = false;
            _payload.DangerousAddRef(ref success);
            try
            {
                byte* payload = (byte*)_payload.DangerousGetHandle();

                if (HasCaseCodec(out var caseCodec))
                    return caseCodec.LoadOptional((IntPtr)payload, out _) ? SwiftOptionalCases.Some : SwiftOptionalCases.None;

                // Simple enum fast path: Swift simple enums use extra-inhabitant encoding.
                // Values 0..N-1 are Some(case), N+ is None. Read the single byte and compare
                // against the case count.
                if (IsSimpleEnumType())
                {
                    return IsSimpleEnumCarrierSome(payload[0]) ? SwiftOptionalCases.Some : SwiftOptionalCases.None;
                }

                // Tag byte fast path: for types without extra inhabitants (optionalSize > innerSize),
                // read the tag byte directly at offset innerSize instead of going through VWT
                // GetEnumTag, which returns incorrect values on some runtimes (Mono on iOS Simulator).
                // Layout: [innerSize bytes payload][1 byte tag: 0=Some, 1=None]
                var tagOffset = GetTagByteOffset();
                if (tagOffset >= 0)
                {
                    return payload[tagOffset] == 0 ? SwiftOptionalCases.Some : SwiftOptionalCases.None;
                }

                // Extra-inhabitant fast path for Bool.
                // Optional<Bool> uses 1-byte extra-inhabitant encoding:
                // 0 = Some(false), 1 = Some(true), 2+ = None.
                // Bypass VWT GetEnumTag which may return incorrect values on Mono.
                if (typeof(T) == typeof(bool))
                {
                    return payload[0] > 1 ? SwiftOptionalCases.None : SwiftOptionalCases.Some;
                }

                var metadata = SwiftObjectHelper<SwiftOptional<T>>.GetTypeMetadata();
                return (SwiftOptionalCases)metadata.ValueWitnessTable->GetEnumTag(payload, metadata);
            }
            finally
            {
                if (success)
                    _payload.DangerousRelease();
            }
        }
    }

    /// <summary>
    /// Returns the tag byte offset for blittable primitive types, or -1 if not applicable.
    /// For Optional&lt;Int32&gt;, the tag byte is at offset 4 (sizeof(Int32)).
    /// Note: Bool is excluded — Optional&lt;Bool&gt; uses extra inhabitants (size 1 == size 1),
    /// not an appended tag byte. Bool falls through to GetTagByteOffset()'s size comparison.
    /// </summary>
    private static int GetBlittablePrimitiveTagOffset()
    {
        if (typeof(T) == typeof(byte) || typeof(T) == typeof(sbyte))
            return 1;
        if (typeof(T) == typeof(short) || typeof(T) == typeof(ushort))
            return 2;
        if (typeof(T) == typeof(int) || typeof(T) == typeof(uint) || typeof(T) == typeof(float))
            return 4;
        if (typeof(T) == typeof(long) || typeof(T) == typeof(ulong) || typeof(T) == typeof(double))
            return 8;
        if (typeof(T) == typeof(nint) || typeof(T) == typeof(nuint))
            return IntPtr.Size;
        return -1;
    }

    /// <summary>
    /// Gets the value of the optional type if the case is Some
    /// </summary>
    public unsafe T Some
    {
        get
        {
            ThrowIfDisposed();
            if (Case != SwiftOptionalCases.Some)
            {
                throw new InvalidOperationException("Cannot get Some when case is None");
            }
            bool success = false;
            _payload.DangerousAddRef(ref success);
            try
            {
                byte* sourcePayload = (byte*)_payload.DangerousGetHandle();

                if (HasCaseCodec(out var someCodec))
                {
                    someCodec.LoadOptional((IntPtr)sourcePayload, out var someValue);
                    return (T)SimpleEnumCaseCodecs.ToEnum(typeof(T), someValue);
                }

                // Simple enum fast path: read the single byte and convert to C# enum.
                // Swift stores enum cases as a single UInt8 (0..N-1), but C# enum : int is 4 bytes.
                // Can't use MarshalFromSwift which would read 4 bytes from a 1-byte payload.
                if (IsSimpleEnumType())
                {
                    return SimpleEnumFromCarrierByte(sourcePayload[0]);
                }

                // Copy the payload out into a fresh, independently-owned wrapper. ExtractCopiedValue
                // dereferences + Arc.Retains a true class payload (the payload word IS the instance
                // pointer), and otherwise takes a value-witness retain for non-POD reference-backed
                // payloads (so disposing the extracted wrapper does not over-release storage _payload
                // still owns), sizing the temporary for the managed read (compact `any Error` modeled as
                // the larger ExistentialContainer1) and balancing ARC across the adopt/copy/move shapes.
                return SwiftMarshal.ExtractCopiedValue<T>(sourcePayload, PayloadSize);
            }
            finally
            {
                if (success)
                    _payload.DangerousRelease();
            }
        }
    }

    /// <summary>
    /// Gets the value of the optional type if the case is Some or the default value if the case is None
    /// </summary>
    public T? Value
    {
        get
        {
            ThrowIfDisposed();
            return Case switch
    {
        SwiftOptionalCases.Some => Some,
        SwiftOptionalCases.None => default(T),
            _ => throw new SwiftRuntimeException($"Unknown case {Case}")
            };
        }
    }

    /// <summary>
    /// Returns true if the case is Some
    /// </summary>
    public bool HasValue
    {
        get { ThrowIfDisposed(); return Case == SwiftOptionalCases.Some; }
    }

    /// <summary>
    /// Creates a SwiftOptional from a nullable value.
    /// Returns None if the value is null, otherwise returns Some with the value.
    /// </summary>
    /// <param name="value">The nullable value to convert.</param>
    /// <returns>A SwiftOptional representing the nullable value.</returns>
    public static SwiftOptional<T> FromNullable(T? value)
    {
        if (value == null)
            return NewNone();
        return NewSome(value);
    }

    /// <summary>
    /// Converts the SwiftOptional to a nullable value.
    /// Returns null if the case is None, otherwise returns the unwrapped value.
    /// </summary>
    /// <returns>The nullable value representation.</returns>
    public T? ToNullable()
    {
        ThrowIfDisposed();
        // NOTE: for a value-type `T`, `T?` here is the *unconstrained* type parameter's nullable
        // form, which collapses to `T` in IL — there is no `Nullable<T>` to carry a None. A genuine
        // None therefore surfaces as `default(T)` (e.g. 0 for int), NOT null. Callers that need a
        // real `T?` for a value-type inner must branch on `HasValue`/`Case` and build the concrete
        // `Nullable<T>` themselves (see OptionalProjection.GetReturnElementConversion). This method
        // is correct for reference-type `T` (where `T?` is a true nullable reference).
        return Case == SwiftOptionalCases.Some ? Some : default;
    }

    /// <summary>
    /// Implicitly converts a SwiftOptional to a nullable value.
    /// </summary>
    public static implicit operator T?(SwiftOptional<T> optional)
    {
        if (optional == null)
            return default;
        return optional.ToNullable();
    }

    /// <summary>
    /// Implicitly converts a nullable value to a SwiftOptional.
    /// </summary>
    public static implicit operator SwiftOptional<T>(T? value)
    {
        return FromNullable(value);
    }

    /// <summary>
    /// Releases the resources used by the SwiftOptional.
    /// </summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposeState, 1) != 0)
            return;
        _payload?.Dispose();
    }

    /// <summary>
    /// Releases the underlying buffer after the value has been consumed by a Swift
    /// <c>@in</c> callee (callee-destroyed parameter convention). Bypasses VWT Destroy to
    /// avoid double-release: the Swift callee already deinitialized the value, so calling
    /// Destroy again on the moved-from buffer would re-release any class fields.
    /// Frees the .NET-allocated memory only.
    /// </summary>
    public unsafe void DisposeAfterConsumption()
    {
        if (Interlocked.Exchange(ref _disposeState, 1) != 0)
            return;
        if (_payload == null) return;
        var ptr = _payload.DangerousGetHandle();
        // Mark the SafeHandle invalid so ReleaseHandle (and its VWT Destroy) does not run.
        _payload.SetHandleAsInvalid();
        if (ptr != IntPtr.Zero)
            NativeMemory.Free((void*)ptr);
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);

    /// <summary>
    /// The case codec of a C# enum <c>T</c> that crosses by case identity
    /// (<see cref="SimpleEnumCaseCodecs"/>). Such an Optional holds Swift's own layout, which the
    /// codec reads and writes; it is not the one-byte encoding below, which assumes the C# constant
    /// is the in-memory tag.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool HasCaseCodec([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out ISimpleEnumCaseCodec? codec)
    {
        codec = null;
        return IsSimpleEnumTypeUncached() && SimpleEnumCaseCodecs.TryGet(typeof(T), out codec);
    }

    /// <summary>A new Optional the codec initializes: <c>nil</c>, or the case <paramref name="value"/> names.</summary>
    private static unsafe SwiftOptional<T> NewFromCaseCodec(ISimpleEnumCaseCodec codec, bool hasValue, T value)
    {
        long scalar = hasValue ? SimpleEnumCaseCodecs.ToInt64(value!) : 0;
        var bufferPtr = (IntPtr)NativeMemory.AllocZeroed(BufferAllocSize);
        if (!codec.StoreOptional(hasValue, scalar, bufferPtr))
        {
            // Nothing was written, so there is nothing to destroy.
            NativeMemory.Free((void*)bufferPtr);
            throw new ArgumentOutOfRangeException(nameof(value), value,
                $"{typeof(T).Name} value {value} names no case of the Swift enum.");
        }
        var instance = new SwiftOptional<T>(bufferPtr, adopt: true);
        return instance;
    }

    /// <summary>
    /// Copies a case-identity enum's Optional as Swift copies it: bitwise when the enum is POD, and
    /// through its value witness when the binary gives it a payload case that holds a reference.
    /// </summary>
    private static unsafe void CopyCaseCodecPayload(void* source, void* destination)
    {
        var metadata = SwiftObjectHelper<SwiftOptional<T>>.GetTypeMetadata();
        if (metadata.ValueWitnessTable->IsNonPOD)
            metadata.ValueWitnessTable->InitializeWithCopy(destination, source, metadata);
        else
            Buffer.MemoryCopy(source, destination, (long)PayloadSize, (long)PayloadSize);
    }

    /// <summary>
    /// Cached case count for simple enums. Swift extra-inhabitant encoding uses a single byte,
    /// so the fast path only applies to enums with fewer than 256 cases. Enums with 256+ cases
    /// use multi-byte tags in Swift and must fall through to the VWT path.
    /// </summary>
    private static readonly int _simpleEnumCaseCount = IsSimpleEnumTypeUncached()
        ? Enum.GetValuesAsUnderlyingType(typeof(T)).Length : 0;

    /// <summary>
    /// Returns true if T is a simple C# enum (not a complex enum implementing ISwiftObject)
    /// AND has fewer than 256 cases (fits in single-byte extra-inhabitant encoding).
    /// Enums with 256+ cases use multi-byte tags and must use the VWT path.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsSimpleEnumType()
    {
        return _simpleEnumCaseCount > 0 && _simpleEnumCaseCount < 256;
    }

    /// <summary>
    /// Raw check for simple enum type without the case count guard.
    /// Used only during static field initialization to avoid circular dependency.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsSimpleEnumTypeUncached()
    {
        return typeof(T).IsEnum && !typeof(ISwiftObject).IsAssignableFrom(typeof(T));
    }

    /// <summary>
    /// The carrier byte of a simple enum value: the low byte of its integer value, whatever the C#
    /// enum's underlying type. A published constant is its case index (below the case count). A
    /// case the binding does not name arrives from generated Swift as an unnamed value counted down
    /// from the top of the underlying type's range, whose low byte is at least <c>0x80</c> and above
    /// the case count, and sign-extends back to that value (<see cref="SimpleEnumFromCarrierByte"/>).
    /// </summary>
    private static byte SimpleEnumCarrierByte(T value) => Unsafe.As<T, byte>(ref value);

    /// <summary>
    /// Whether a carrier byte holds a value: a case index, or an unnamed value's high byte. The case
    /// count itself is <c>nil</c>, and so is a byte between it and <c>0x80</c>, which nothing writes.
    /// </summary>
    private static bool IsSimpleEnumCarrierSome(byte carrier)
    {
        int count = SimpleEnumCaseCount();
        return carrier < count || (carrier > count && carrier >= 0x80);
    }

    /// <summary>The value a carrier byte holds (see <see cref="SimpleEnumCarrierByte"/>).</summary>
    private static T SimpleEnumFromCarrierByte(byte carrier)
    {
        long value = carrier < SimpleEnumCaseCount() ? carrier : (sbyte)carrier;
        return (T)Enum.ToObject(typeof(T), value);
    }

    /// <summary>
    /// Gets the cached number of cases in a simple C# enum.
    /// Used as the None discriminator for extra-inhabitant encoding.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int SimpleEnumCaseCount()
    {
        return _simpleEnumCaseCount;
    }
}

internal static class PInvokesForSwiftOptional
{
    [DllImport(KnownLibraries.SwiftCore, EntryPoint = "$sSqMa")]
    public static extern TypeMetadata _MetadataAccessor(TypeMetadataRequest request, TypeMetadata typeMetadata);
}
