// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System.Runtime.InteropServices;
using Swift;
using Swift.Runtime;
using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// The runtime's carriers for a Swift-vended <c>any Encodable</c> / <c>any Decodable</c>. Each wraps
/// the one-witness-table container, implements the marker interface, and is registered as the
/// marker's carrier with the standard library's protocol descriptor, so a refining protocol's proxy
/// can be retargeted to it. A C# implementation of a marker has no Swift conformance to carry and is
/// refused.
/// </summary>
public class SwiftCodingExistentialTests
{
    private sealed class CSharpEncodable : ISwiftEncodable { }

    private sealed class CSharpDecodable : ISwiftDecodable { }

    [Fact]
    public void TheCarriersRefuseACSharpImplementation()
    {
        Assert.Throws<NotSupportedException>(() => new SwiftEncodableExistential(new CSharpEncodable()));
        Assert.Throws<NotSupportedException>(() => new SwiftEncodableExistential(new CSharpEncodable(), ProxyImplOwnership.ConsumerOwned));
        Assert.Throws<NotSupportedException>(() => new SwiftDecodableExistential(new CSharpDecodable()));
        Assert.Throws<NotSupportedException>(() => new SwiftDecodableExistential(new CSharpDecodable(), ProxyImplOwnership.ConsumerOwned));
    }

    [Fact]
    public void ABorrowedCarrierHandsOutItsContainerUntilDisposed()
    {
        var container = new ExistentialContainer1 { Payload0 = 11, Payload1 = 22, Payload2 = 33, ObjectMetadata = TypeMetadata.FromHandle(44) };
        container[0] = 55;

        var encodable = new SwiftEncodableExistential(container);
        var convertible = (ISwiftExistentialConvertible<ExistentialContainer1>)encodable;
        Assert.False(encodable.IsDisposed);
        var read = convertible.GetExistentialContainer();
        Assert.Equal(container.Payload0, read.Payload0);
        Assert.Equal(container.ObjectMetadata.Handle, read.ObjectMetadata.Handle);
        Assert.Equal(container[0], read[0]);

        // A borrowed carrier releases nothing (the payload words here are not a Swift value), and a
        // second Dispose is a no-op.
        encodable.Dispose();
        encodable.Dispose();
        Assert.True(encodable.IsDisposed);
        Assert.Throws<ObjectDisposedException>(() => convertible.GetExistentialContainer());

        var decodable = new SwiftDecodableExistential(container);
        decodable.Dispose();
        Assert.True(decodable.IsDisposed);
        Assert.Throws<ObjectDisposedException>(() => ((ISwiftExistentialConvertible<ExistentialContainer1>)decodable).GetExistentialContainer());
    }

    [DllImport("/usr/lib/swift/libswiftCore.dylib")]
    private static extern nuint swift_retainCount(IntPtr heapObject);

    /// <summary>
    /// An owned carrier over a Swift array (its one word is the array's storage object), so the
    /// storage's retain count shows who holds a reference.
    /// </summary>
    private static unsafe SwiftEncodableExistential OwnedArrayCarrier(SwiftArray<int> array, out IntPtr storage)
    {
        var arrayMetadata = TypeMetadata.GetTypeMetadataOrThrow<SwiftArray<int>>();
        var container = new ExistentialContainer1 { ObjectMetadata = arrayMetadata };
        container[0] = 1; // the witness-table word is carried, never called here
        arrayMetadata.ValueWitnessTable->InitializeWithCopy(&container, (void*)array.Payload.DangerousGetHandle(), arrayMetadata);
        storage = container.Payload0;
        return new SwiftEncodableExistential(container, ownsContainer: true);
    }

    [MacOSFact]
    public unsafe void MarshallingTheCarrierGivesTheDestinationItsOwnReference()
    {
        using var array = new SwiftArray<int>(new[] { 1, 2, 3 });
        var carrier = OwnedArrayCarrier(array, out var storage);
        var held = swift_retainCount(storage);

        var source = ((ISwiftExistentialConvertible<ExistentialContainer1>)carrier).GetExistentialContainer();
        Span<byte> destination = new byte[source.SizeOf];
        Assert.Equal(source.SizeOf, carrier.MarshalToSwift(ref destination));
        var copy = MemoryMarshal.Read<ExistentialContainer1>(destination);
        Assert.Equal(source.Payload0, copy.Payload0);
        Assert.Equal(source.ObjectMetadata.Handle, copy.ObjectMetadata.Handle);
        Assert.Equal(source[0], copy[0]);
        Assert.Equal(held + 1, swift_retainCount(storage));

        // The destination's reference outlives the carrier's.
        carrier.Dispose();
        Assert.Equal(held, swift_retainCount(storage));
        SwiftEncodableExistential.GetTypeMetadata().ValueWitnessTable->Destroy(&copy, SwiftEncodableExistential.GetTypeMetadata());
        Assert.Equal(held - 1, swift_retainCount(storage));

        Span<byte> tooSmall = new byte[source.SizeOf - 1];
        var threw = false;
        try { new SwiftEncodableExistential(source).MarshalToSwift(ref tooSmall); }
        catch (ArgumentException) { threw = true; }
        Assert.True(threw, "a destination smaller than the container is refused");
    }

    [MacOSFact]
    public void ACarrierInAGenericContainerHoldsItsOwnReference()
    {
        using var array = new SwiftArray<int>(new[] { 4, 5, 6 });
        var carrier = OwnedArrayCarrier(array, out var storage);
        var held = swift_retainCount(storage);

        var optional = SwiftOptional<SwiftEncodableExistential>.NewSome(carrier);
        Assert.Equal(held + 1, swift_retainCount(storage));
        carrier.Dispose();
        Assert.Equal(held, swift_retainCount(storage));

        // Reading the value back takes another reference, owned by the carrier it returns.
        var read = optional.Value;
        Assert.NotNull(read);
        Assert.False(read!.IsDisposed);
        Assert.Equal(held + 1, swift_retainCount(storage));
        read.Dispose();
        Assert.Equal(held, swift_retainCount(storage));

        optional.Dispose();
        Assert.Equal(held - 1, swift_retainCount(storage));
    }

    [Fact]
    public void TheMarkersAreRegisteredWithTheirCarriers()
    {
        Assert.Equal(typeof(SwiftEncodableExistential), SwiftProtocolRegistry.ProxyTypeOf(typeof(ISwiftEncodable)));
        Assert.Equal(typeof(SwiftDecodableExistential), SwiftProtocolRegistry.ProxyTypeOf(typeof(ISwiftDecodable)));
        Assert.False(SwiftProtocolRegistry.IsClassBoundProxy(typeof(SwiftEncodableExistential)));
        Assert.False(SwiftProtocolRegistry.IsClassBoundProxy(typeof(SwiftDecodableExistential)));
    }

    [MacOSFact]
    public void TheCarrierMetadataIsTheOneWitnessTableExistential()
    {
        var encodable = SwiftEncodableExistential.GetTypeMetadata();
        var decodable = SwiftDecodableExistential.GetTypeMetadata();
        Assert.NotEqual(IntPtr.Zero, encodable.Handle);
        Assert.NotEqual(IntPtr.Zero, decodable.Handle);
        Assert.NotEqual(encodable.Handle, decodable.Handle);
        // Three inline words, the dynamic type, and one witness table.
        Assert.Equal((nuint)(5 * IntPtr.Size), encodable.Size);
        Assert.Equal((nuint)(5 * IntPtr.Size), decodable.Size);
        Assert.Equal(encodable.Handle, SwiftEncodableExistential.GetTypeMetadata().Handle);
    }

    [Fact]
    public void TheCarriersHaveNoConformanceDescriptor()
    {
        Assert.Throws<NotSupportedException>(() => SwiftEncodableExistential.GetProtocolConformanceDescriptor<ISwiftEncodable>());
        Assert.Throws<NotSupportedException>(() => SwiftDecodableExistential.GetProtocolConformanceDescriptor<ISwiftDecodable>());
    }
}
