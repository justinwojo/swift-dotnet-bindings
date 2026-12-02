// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

namespace Swift.Runtime;

/// <summary>
/// A Swift <c>any Encodable</c> value: what a member returning <c>any Encodable</c> (or an
/// optional of it, or a protocol requirement of that type) hands back as <see cref="ISwiftEncodable"/>.
/// Passing it back to a member that takes <c>any Encodable</c> hands Swift the same value.
/// </summary>
/// <remarks>
/// <para>
/// <c>Encodable</c>'s requirement, <c>encode(to:)</c>, takes an <c>any Encoder</c> that a C# type
/// cannot implement, so there is no C# conformer to dispatch back to: this carrier only holds a value
/// Swift created. A C# implementation of <see cref="ISwiftEncodable"/> passed to Swift is refused
/// before the call (<see cref="NotSupportedException"/>); a bound Swift type conforming to
/// <c>Encodable</c> is passed as itself.
/// </para>
/// <para>
/// A value read from a Swift return is owned: the carrier releases it on <see cref="Dispose"/> or
/// when it is finalized. A value lent for the length of a call (a borrowed argument of a callback)
/// is not, and must not be kept past that call.
/// </para>
/// </remarks>
public sealed class SwiftEncodableExistential
    : ISwiftEncodable, ISwiftObject, ISwiftExistentialConvertible<ExistentialContainer1>
{
    internal const string DescriptorSymbol = "$sSEMp";

    private static readonly Lazy<TypeMetadata> s_metadata =
        new(() => SwiftCodingExistentials.GetExistentialMetadata(DescriptorSymbol, "Encodable"));

    private SwiftCodingExistentials.Holder _holder;

    /// <summary>
    /// Refuses a C# implementation: Swift could never call its <c>encode(to:)</c>.
    /// </summary>
    /// <exception cref="NotSupportedException">Always.</exception>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public SwiftEncodableExistential(ISwiftEncodable implementation)
        => throw SwiftCodingExistentials.ImplementationRefusal(implementation, "Encodable", "encode(to:)");

    /// <summary>
    /// Refuses a C# implementation: Swift could never call its <c>encode(to:)</c>.
    /// </summary>
    /// <exception cref="NotSupportedException">Always.</exception>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public SwiftEncodableExistential(ISwiftEncodable implementation, ProxyImplOwnership ownership)
        => throw SwiftCodingExistentials.ImplementationRefusal(implementation, "Encodable", "encode(to:)");

    /// <summary>
    /// Wraps an <c>any Encodable</c> container.
    /// </summary>
    /// <param name="container">The container.</param>
    /// <param name="ownsContainer">True when the container holds a <c>+1</c> this carrier now owns
    /// and releases (a Swift return); false when it is borrowed for the length of a call.</param>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public SwiftEncodableExistential(ExistentialContainer1 container, bool ownsContainer = false)
    {
        _holder = new SwiftCodingExistentials.Holder(container, ownsContainer, ownsContainer ? GetTypeMetadata() : default);
        if (!ownsContainer)
            GC.SuppressFinalize(this);
        SwiftDisposeScope.TryRegister(this);
    }

    /// <summary>Whether the value has been released.</summary>
    public bool IsDisposed => _holder.IsReleased;

    ExistentialContainer1 ISwiftExistentialConvertible<ExistentialContainer1>.GetExistentialContainer()
        => _holder.Borrow(this);

    /// <summary>The <c>any Encodable</c> type metadata.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static TypeMetadata GetTypeMetadata() => s_metadata.Value;

    /// <summary>Wraps a copy of the value stored at <paramref name="payload"/>, which the carrier owns.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static ISwiftObject NewFromPayload(IntPtr payload)
        => new SwiftEncodableExistential(SwiftCodingExistentials.CopyOut(payload, GetTypeMetadata()), ownsContainer: true);

    /// <summary>The carrier takes its own copy of a value read from a payload, and gives one to Swift.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static PayloadConstructionSemantics PayloadConstructionSemantics => PayloadConstructionSemantics.Copy;

    /// <summary>Initializes <paramref name="swiftDestSpan"/> with a copy of the value, which the destination owns.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public int MarshalToSwift(ref Span<byte> swiftDestSpan) => _holder.CopyTo(this, ref swiftDestSpan, GetTypeMetadata());

    /// <summary>Not available: the carrier is an existential, not a conforming type.</summary>
    /// <exception cref="NotSupportedException">Always.</exception>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static ProtocolConformanceDescriptor GetProtocolConformanceDescriptor<TProtocol>() where TProtocol : class
        => throw SwiftCodingExistentials.ConformanceDescriptorRefusal("Encodable");

    /// <summary>Releases an owned value. Safe to call more than once.</summary>
    public void Dispose()
    {
        _holder.Release(finalizing: false);
        GC.SuppressFinalize(this);
    }

    /// <summary>Releases an owned value that was never disposed.</summary>
    ~SwiftEncodableExistential() => _holder.Release(finalizing: true);
}

/// <summary>
/// A Swift <c>any Decodable</c> value: what a member returning <c>any Decodable</c> (or an
/// optional of it, or a protocol requirement of that type) hands back as <see cref="ISwiftDecodable"/>.
/// Passing it back to a member that takes <c>any Decodable</c> hands Swift the same value, so Swift
/// can still reach its dynamic type's <c>init(from:)</c>.
/// </summary>
/// <remarks>
/// <c>Decodable</c>'s requirement, <c>init(from:)</c>, takes an <c>any Decoder</c> that a C# type
/// cannot implement, so this carrier only holds a value Swift created; see
/// <see cref="SwiftEncodableExistential"/> for the ownership rules, which are the same.
/// </remarks>
public sealed class SwiftDecodableExistential
    : ISwiftDecodable, ISwiftObject, ISwiftExistentialConvertible<ExistentialContainer1>
{
    internal const string DescriptorSymbol = "$sSeMp";

    private static readonly Lazy<TypeMetadata> s_metadata =
        new(() => SwiftCodingExistentials.GetExistentialMetadata(DescriptorSymbol, "Decodable"));

    private SwiftCodingExistentials.Holder _holder;

    /// <summary>
    /// Refuses a C# implementation: Swift could never call its <c>init(from:)</c>.
    /// </summary>
    /// <exception cref="NotSupportedException">Always.</exception>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public SwiftDecodableExistential(ISwiftDecodable implementation)
        => throw SwiftCodingExistentials.ImplementationRefusal(implementation, "Decodable", "init(from:)");

    /// <summary>
    /// Refuses a C# implementation: Swift could never call its <c>init(from:)</c>.
    /// </summary>
    /// <exception cref="NotSupportedException">Always.</exception>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public SwiftDecodableExistential(ISwiftDecodable implementation, ProxyImplOwnership ownership)
        => throw SwiftCodingExistentials.ImplementationRefusal(implementation, "Decodable", "init(from:)");

    /// <summary>
    /// Wraps an <c>any Decodable</c> container.
    /// </summary>
    /// <param name="container">The container.</param>
    /// <param name="ownsContainer">True when the container holds a <c>+1</c> this carrier now owns
    /// and releases (a Swift return); false when it is borrowed for the length of a call.</param>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public SwiftDecodableExistential(ExistentialContainer1 container, bool ownsContainer = false)
    {
        _holder = new SwiftCodingExistentials.Holder(container, ownsContainer, ownsContainer ? GetTypeMetadata() : default);
        if (!ownsContainer)
            GC.SuppressFinalize(this);
        SwiftDisposeScope.TryRegister(this);
    }

    /// <summary>Whether the value has been released.</summary>
    public bool IsDisposed => _holder.IsReleased;

    ExistentialContainer1 ISwiftExistentialConvertible<ExistentialContainer1>.GetExistentialContainer()
        => _holder.Borrow(this);

    /// <summary>The <c>any Decodable</c> type metadata.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static TypeMetadata GetTypeMetadata() => s_metadata.Value;

    /// <summary>Wraps a copy of the value stored at <paramref name="payload"/>, which the carrier owns.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static ISwiftObject NewFromPayload(IntPtr payload)
        => new SwiftDecodableExistential(SwiftCodingExistentials.CopyOut(payload, GetTypeMetadata()), ownsContainer: true);

    /// <summary>The carrier takes its own copy of a value read from a payload, and gives one to Swift.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static PayloadConstructionSemantics PayloadConstructionSemantics => PayloadConstructionSemantics.Copy;

    /// <summary>Initializes <paramref name="swiftDestSpan"/> with a copy of the value, which the destination owns.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public int MarshalToSwift(ref Span<byte> swiftDestSpan) => _holder.CopyTo(this, ref swiftDestSpan, GetTypeMetadata());

    /// <summary>Not available: the carrier is an existential, not a conforming type.</summary>
    /// <exception cref="NotSupportedException">Always.</exception>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static ProtocolConformanceDescriptor GetProtocolConformanceDescriptor<TProtocol>() where TProtocol : class
        => throw SwiftCodingExistentials.ConformanceDescriptorRefusal("Decodable");

    /// <summary>Releases an owned value. Safe to call more than once.</summary>
    public void Dispose()
    {
        _holder.Release(finalizing: false);
        GC.SuppressFinalize(this);
    }

    /// <summary>Releases an owned value that was never disposed.</summary>
    ~SwiftDecodableExistential() => _holder.Release(finalizing: true);
}

/// <summary>
/// What the two coding carriers share: the container and its ownership, the <c>any P</c> metadata,
/// the refusals, and the registration that lets a refining protocol's value be passed as one.
/// </summary>
internal static class SwiftCodingExistentials
{
    /// <summary>
    /// Registers <c>Encodable</c> and <c>Decodable</c> with <see cref="SwiftProtocolRegistry"/>: their
    /// carriers, and their protocol descriptors in the standard library. A binding's proxy of a
    /// protocol refining either one, passed where <c>any Encodable</c> or <c>any Decodable</c> is
    /// expected, is then handed to Swift with that protocol's own witness table.
    /// </summary>
    internal static void Register()
    {
        SwiftProtocolRegistry.Register(typeof(ISwiftEncodable), typeof(SwiftEncodableExistential),
            isClassBound: false, KnownLibraries.SwiftCore, SwiftEncodableExistential.DescriptorSymbol);
        SwiftProtocolRegistry.Register(typeof(ISwiftDecodable), typeof(SwiftDecodableExistential),
            isClassBound: false, KnownLibraries.SwiftCore, SwiftDecodableExistential.DescriptorSymbol);
    }

    internal static NotSupportedException ImplementationRefusal(object? implementation, string protocol, string requirement)
        => new($"Cannot pass {implementation?.GetType().Name ?? "null"} to Swift as 'any {protocol}': " +
               $"Swift would call its {requirement}, which takes an encoder or decoder existential a C# type " +
               $"cannot implement. Pass a bound Swift type that conforms to {protocol}, or a value Swift returned.");

    internal static NotSupportedException ConformanceDescriptorRefusal(string protocol)
        => new($"'any {protocol}' is an existential, not a conforming type: it has no conformance descriptor.");

    /// <summary>
    /// The <c>any P</c> metadata of a standard-library protocol, built from its descriptor. Called
    /// lazily, never from a type initializer (Mono asserts on this call there).
    /// </summary>
    internal static TypeMetadata GetExistentialMetadata(string descriptorSymbol, string protocol)
    {
        var descriptor = ProtocolDescriptor.LoadFromSymbol(KnownLibraries.SwiftCore, descriptorSymbol);
        try
        {
            return TypeMetadata.GetOpaqueExistentialTypeMetadata(descriptor);
        }
        catch (SwiftRuntimeException e)
        {
            throw new SwiftRuntimeException($"Failed to get 'any {protocol}' existential metadata.", e);
        }
    }

    /// <summary>
    /// A copy of the <c>any P</c> value at <paramref name="source"/>, retained through the
    /// existential's value witness, so the copy and the source are released independently.
    /// </summary>
    internal static unsafe ExistentialContainer1 CopyOut(IntPtr source, TypeMetadata metadata)
    {
        ExistentialContainer1 copy = default;
        metadata.ValueWitnessTable->InitializeWithCopy(&copy, (void*)source, metadata);
        return copy;
    }

    /// <summary>
    /// The container and whether the carrier owns it. A copy handed out goes through the
    /// existential's value-witness copy, so it holds its own reference; releasing goes through the
    /// value-witness destroy, the finalizer-safe trampoline when finalizing.
    /// </summary>
    internal struct Holder
    {
        private ExistentialContainer1 _container;
        private readonly bool _owns;
        private readonly TypeMetadata _containerMetadata;
        private int _released;

        /// <param name="container">The container.</param>
        /// <param name="owns">Whether the carrier releases the container's value.</param>
        /// <param name="containerMetadata">The <c>any P</c> metadata, resolved by the owning
        /// carrier up front so neither release path looks it up (the finalizer must not).</param>
        public Holder(ExistentialContainer1 container, bool owns, TypeMetadata containerMetadata)
        {
            _container = container;
            _owns = owns;
            _containerMetadata = containerMetadata;
        }

        public readonly bool IsReleased => Volatile.Read(ref Unsafe.AsRef(in _released)) != 0;

        public readonly ExistentialContainer1 Borrow(object owner)
        {
            ObjectDisposedException.ThrowIf(IsReleased, owner);
            return _container;
        }

        public unsafe int CopyTo(object owner, ref Span<byte> destination, TypeMetadata metadata)
        {
            ObjectDisposedException.ThrowIf(IsReleased, owner);
            var size = _container.SizeOf;
            if (destination.Length < size)
                throw new ArgumentException("Destination span too small", nameof(destination));
            fixed (ExistentialContainer1* source = &_container)
            fixed (byte* target = destination)
                metadata.ValueWitnessTable->InitializeWithCopy(target, source, metadata);
            return size;
        }

        public unsafe void Release(bool finalizing)
        {
            if (Interlocked.Exchange(ref _released, 1) != 0 || !_owns)
                return;
            fixed (ExistentialContainer1* pinned = &_container)
            {
                if (finalizing)
                    InteropServices.SwiftMarshal.DestroyWireBufferRetainsFinalizerSafe((IntPtr)pinned, _containerMetadata);
                else
                    InteropServices.SwiftMarshal.DestroyWireBufferRetains((IntPtr)pinned, _containerMetadata);
            }
        }
    }
}
