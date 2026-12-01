// Copyright (c) Microsoft Corporation.
// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.InteropServices;
using Swift;
using Swift.Runtime;
using Xunit;

// Disable xUnit collection size analyzer - we're testing Count property directly
#pragma warning disable xUnit2013

namespace BindingsGeneration.Tests;

public class SwiftArrayTests : IClassFixture<SwiftArrayTests.TestFixture>
{
    private readonly TestFixture _fixture;

    public SwiftArrayTests(TestFixture fixture)
    {
        _fixture = fixture;
    }

    public class TestFixture
    {
        static TestFixture()
        {
        }

        private static void InitializeResources()
        {
        }
    }

    [Fact]
    public void SmokeTest()
    {
        var metadata = TypeMetadata.GetTypeMetadataOrThrow<SwiftArray<int>>();
        // sizeof(ArrayBuffer)
        Assert.Equal((nuint)8, metadata.Size);

        var array = new SwiftArray<int>();
        Assert.Equal(0, array.Count);
    }

    [Fact]
    public void LargeArray()
    {
        using var array = new SwiftArray<int>();
        // Cross multiple growth boundaries through the scalar Append path.
        const int count = 16_385;
        for (int i = 0; i < count; i++)
        {
            array.Append(i);
        }
        Assert.Equal(count, array.Count);

        Assert.Equal(0, array[0]);
        Assert.Equal(1, array[1]);
        Assert.Equal(count - 1, array[count - 1]);
    }

    [Fact]
    public void FromEnumerable_CopiesItemsInOrder()
    {
        var source = new List<int> { 3, 1, 4 };
        var array = SwiftArray<int>.FromEnumerable(source);

        Assert.Equal(3, array.Count);
        Assert.Equal(3, array[0]);
        Assert.Equal(1, array[1]);
        Assert.Equal(4, array[2]);
    }

    [Fact]
    public void Enumerator_IteratesInOrder()
    {
        var array = new SwiftArray<int>();
        array.Append(10);
        array.Append(20);
        array.Append(30);

        var results = new List<int>();
        foreach (var item in array)
        {
            results.Add(item);
        }

        Assert.Equal(new List<int> { 10, 20, 30 }, results);
    }

    [Fact]
    public unsafe void ArrayDispose()
    {
        var array = new SwiftArray<int>();
        Assert.Equal(0, array.Count);
        // An empty array is singleton and it's count doesn't change with new instances
        // https://github.com/swiftlang/swift/blob/50a98d3055e5a636d80c376a99b4eea35387cd0d/stdlib/public/SwiftShims/swift/shims/GlobalObjects.h#L44
        Assert.True(Arc.RetainCount(*(IntPtr*)array.Payload.DangerousGetHandle()) > 1);

        array.Append(42);
        Assert.Equal(1, array.Count);
        Assert.Equal(1, Arc.RetainCount(*(IntPtr*)array.Payload.DangerousGetHandle()));
        Arc.Retain(*(IntPtr*)array.Payload.DangerousGetHandle());
        Assert.Equal(2, Arc.RetainCount(*(IntPtr*)array.Payload.DangerousGetHandle()));

        var handle = *(IntPtr*)array.Payload.DangerousGetHandle();
        array.Payload.Dispose();
        Assert.Equal(1, Arc.RetainCount(handle));
        Arc.Release(handle);
    }

    [Fact]
    public void GetProtocolConformanceDescriptor_UnknownProtocol_Throws()
    {
        // .NET 10 may wrap in TargetInvocationException or throw SwiftRuntimeException directly
        var ex = Record.Exception(() =>
            ProtocolConformanceDescriptorHelper<SwiftArray<int>, ITestProtocol>.GetProtocolConformanceDescriptor());
        Assert.NotNull(ex);
        if (ex is System.Reflection.TargetInvocationException tie)
            Assert.IsType<SwiftRuntimeException>(tie.InnerException);
        else
            Assert.IsType<SwiftRuntimeException>(ex);
    }

    private void PrimitiveArrayTest<T>(T value1, T value2, T overwriteValue)
    {
        var metadata = TypeMetadata.GetTypeMetadataOrThrow<SwiftArray<T>>();
        Assert.True(metadata.Size > 0);

        using var array = new SwiftArray<T>();
        Assert.Equal(0, array.Count);

        array.Append(value1);
        Assert.Equal(1, array.Count);
        Assert.Equal(value1, array[0]);

        array.Append(value2);
        Assert.Equal(2, array.Count);
        Assert.Equal(value2, array[1]);

        array[1] = overwriteValue;
        Assert.Equal(overwriteValue, array[1]);
        array[1] = value2;

        array[0] = overwriteValue;
        Assert.Equal(overwriteValue, array[0]);

        array.Insert(1, value1);
        Assert.Equal(3, array.Count);
        Assert.Equal(value1, array[1]);
        Assert.Equal(value2, array[2]);

        array.Remove(1);
        Assert.Equal(2, array.Count);

        Assert.Equal(overwriteValue, array[0]);
        Assert.Equal(value2, array[1]);

        array.Remove(0);
        Assert.Equal(1, array.Count);
        Assert.Equal(value2, array[0]);
        array.Append(value1);
        array.RemoveAll();
        Assert.Equal(0, array.Count);
    }

    [Fact] public void ArrayTestSByte() => PrimitiveArrayTest<sbyte>(42, 17, 100);
    [Fact] public void ArrayTestByte() => PrimitiveArrayTest<byte>(42, 17, 100);
    [Fact] public void ArrayTestShort() => PrimitiveArrayTest<short>(42, 17, 100);
    [Fact] public void ArrayTestUShort() => PrimitiveArrayTest<ushort>(42, 17, 100);
    [Fact] public void ArrayTestInt() => PrimitiveArrayTest<int>(42, 17, 100);
    [Fact] public void ArrayTestUInt() => PrimitiveArrayTest<uint>(42, 17, 100);
    [Fact] public void ArrayTestLong() => PrimitiveArrayTest<long>(42, 17, 100);
    [Fact] public void ArrayTestULong() => PrimitiveArrayTest<ulong>(42, 17, 100);
    [Fact] public void ArrayTestFloat() => PrimitiveArrayTest<float>(4.2f, 1.7f, 10.0f);
    [Fact] public void ArrayTestDouble() => PrimitiveArrayTest<double>(4.2, 1.7, 10.0);
    [Fact] public void ArrayTestBool() => PrimitiveArrayTest<bool>(true, false, true);

    [Fact]
    public void Materialization_PreservesAnEmptyAndPopulatedArraysContents()
    {
        using var array = new SwiftArray<int>();
        Assert.True(array.ToArray().Length == 0, "Empty ToArray returned elements.");
        Assert.True(array.ToList().Count == 0, "Empty ToList returned elements.");
        Assert.Equal("SwiftArray<Int32>[0]", array.ToString());

        foreach (var value in new[] { 10, 20, 30 })
            array.Append(value);
        int[] expected = [10, 20, 30];
        var materializedArray = array.ToArray();
        var materializedList = array.ToList();
        Assert.True(expected.SequenceEqual(materializedArray), $"ToArray returned [{string.Join(", ", materializedArray)}].");
        Assert.True(expected.SequenceEqual(materializedList), $"ToList returned [{string.Join(", ", materializedList)}].");
        Assert.Equal("SwiftArray<Int32>[3]", array.ToString());
    }

    [Fact]
    public void ToArray_WithSwiftString_PreservesValues()
    {
        var array = new SwiftArray<SwiftString>();
        array.Append(new SwiftString("Hello"));
        array.Append(new SwiftString("World"));

        var result = array.ToArray();
        Assert.Equal(2, result.Length);
        Assert.Equal("Hello", result[0].ToString());
        Assert.Equal("World", result[1].ToString());
    }

    [Fact]
    public void ToList_WithSwiftString_PreservesValues()
    {
        var array = new SwiftArray<SwiftString>();
        array.Append(new SwiftString("Foo"));
        array.Append(new SwiftString("Bar"));

        var result = array.ToList();
        Assert.Equal(2, result.Count);
        Assert.Equal("Foo", result[0].ToString());
        Assert.Equal("Bar", result[1].ToString());
    }

    [Fact]
    public void Constructor_FromArray_CopiesElements()
    {
        var array = new SwiftArray<int>(new[] { 1, 2, 3 });
        Assert.Equal(3, array.Count);
        Assert.Equal(1, array[0]);
        Assert.Equal(2, array[1]);
        Assert.Equal(3, array[2]);
    }

    [Fact]
    public void Constructor_FromEnumerable_CopiesElements()
    {
        var list = new List<int> { 10, 20, 30 };
        var array = new SwiftArray<int>(list);
        Assert.Equal(3, array.Count);
        Assert.Equal(10, array[0]);
        Assert.Equal(20, array[1]);
        Assert.Equal(30, array[2]);
    }

    [Fact]
    public void ImplicitConversion_FromArray()
    {
        SwiftArray<int> array = new[] { 1, 2, 3 };
        Assert.Equal(3, array.Count);
        Assert.Equal(1, array[0]);
        Assert.Equal(2, array[1]);
        Assert.Equal(3, array[2]);
    }

    [Fact]
    public void ArrayFactoriesAndConversions_RejectNull()
    {
        foreach (var (operation, create) in new (string, Action)[]
        {
            ("FromEnumerable", () => SwiftArray<int>.FromEnumerable(null!)),
            ("array constructor", () => new SwiftArray<int>((int[])null!)),
            ("enumerable constructor", () => new SwiftArray<int>((IEnumerable<int>)null!)),
            ("implicit conversion", () => { SwiftArray<int> array = (int[])null!; }),
        })
        {
            var error = Record.Exception(create);
            Assert.True(error?.GetType() == typeof(ArgumentNullException),
                $"{operation}: expected ArgumentNullException, got {error}.");
        }
    }

    [Fact]
    public void Indexer_GetAndSetRejectBothBounds()
    {
        using var array = new SwiftArray<int>(new[] { 1, 2, 3 });
        foreach (var index in new[] { -1, 3 })
        {
            var getError = Record.Exception(() => { _ = array[index]; });
            Assert.True(getError?.GetType() == typeof(ArgumentOutOfRangeException),
                $"Getting index {index}: expected ArgumentOutOfRangeException, got {getError}.");
            var setError = Record.Exception(() => { array[index] = 99; });
            Assert.True(setError?.GetType() == typeof(ArgumentOutOfRangeException),
                $"Setting index {index}: expected ArgumentOutOfRangeException, got {setError}.");
        }
    }

    [Fact]
    public void ListInterface_FindsAndCopiesElementsInOrder()
    {
        using var array = new SwiftArray<int>(new[] { 10, 20, 30 });
        var list = (IList<int>)array;
        Assert.Equal(1, list.IndexOf(20));
        Assert.True(list.Contains(20), "Contains missed 20.");
        Assert.False(list.Contains(99), "Contains found missing value 99.");
        var destination = new int[5];
        list.CopyTo(destination, 1);
        Assert.Equal(new[] { 0, 10, 20, 30, 0 }, destination);
    }

    [Fact]
    public void AsProjected_NullSelector_Throws()
    {
        var array = new SwiftArray<int>(new[] { 1, 2, 3 });
        Assert.Throws<ArgumentNullException>(() => array.AsProjected<string>(null!));
    }

    [Fact]
    public void ArrayTestString()
    {
        var value1 = new SwiftString("Hello");
        var value2 = new SwiftString("World");
        var overwriteValue = new SwiftString("String");
        var metadata = TypeMetadata.GetTypeMetadataOrThrow<SwiftArray<SwiftString>>();
        Assert.True(metadata.Size > 0);

        var array = new SwiftArray<SwiftString>();
        Assert.Equal(0, array.Count);

        array.Append(value1);
        Assert.Equal(1, array.Count);
        Assert.Equal(value1.ToString(), array[0].ToString());

        array.Append(value2);
        Assert.Equal(2, array.Count);
        Assert.Equal(value2.ToString(), array[1].ToString());

        array[0] = overwriteValue;
        Assert.Equal(overwriteValue.ToString(), array[0].ToString());

        array.Insert(1, value1);
        Assert.Equal(3, array.Count);

        array.Remove(1);
        Assert.Equal(2, array.Count);

        Assert.Equal(overwriteValue.ToString(), array[0].ToString());
        Assert.Equal(value2.ToString(), array[1].ToString());

        array.RemoveAll();
        Assert.Equal(0, array.Count);
    }
}
