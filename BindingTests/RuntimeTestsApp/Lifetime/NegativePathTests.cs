// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using Swift;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Lifetime;

/// <summary>
/// Negative-path tests: invalid inputs, error conditions, edge cases that
/// should produce well-defined errors rather than crashes or corruption.
/// </summary>
public class NegativePathTests : TestBase
{
    public NegativePathTests(TestResults results) : base(results) { }

    // ---- 0.10.0 Layer C lifetime harness (populated by Bundles 1 and 3) ------
    //
    // Long-running / GC-pressure assertions for this class are gated by
    // `TestRunFlags.Lifetime` — set via `nuke binding-tests --lifetime`. Off by
    // default for inner-loop simulator runs; enabled unconditionally on the
    // integration serial gate. The 0.10.0 SafeHandle-refcount and
    // closure-lifetime bundles will populate methods here that loop a repro
    // pattern ~10k times with `GC.Collect()` between runs and assert
    // deterministic Swift alloc/dealloc counters return to baseline,
    // `CFGetRetainCount` returns to baseline for bridged ObjC objects, RSS
    // stays under a budget, and no finalizer-thread exceptions are logged.
    // Layer C — lifetime harness: exercises error and negative-path disposal.

    #region Invalid Enum FromRawValue

    public void TestSimpleEnumCasesHaveDistinctTags()
    {
        AssertEqual(Direction.North, (Direction)0, "Direction: North has tag 0");
        AssertEqual(Direction.South, (Direction)1, "Direction: South has tag 1");
        var directions = new[] { Direction.North, Direction.South, Direction.East, Direction.West };
        AssertEqual(4, directions.Distinct().Count(), "Direction: every direction has a distinct tag");
        AssertTrue(Color.Red != Color.Green, "Color: Red and Green have distinct tags");
    }

    public void TestStringEnumsRejectUnknownRawValues()
    {
        AssertNull(StatusCode.FromRawValue("NONEXISTENT"), "StatusCode: unknown input");
        AssertNull(StatusCode.FromRawValue(""), "StatusCode: empty input");
        AssertNull(LogLevel.FromRawValue("NOT_A_LEVEL"), "LogLevel: unknown input");
        AssertNull(LogLevel.FromRawValue("[info]"), "LogLevel: wrong case");
        AssertNull(Greeting.FromRawValue("not_a_greeting"), "Greeting: unknown input");
        AssertNull(NetworkConfig.HttpMethod.FromRawValue("INVALID_METHOD"), "HttpMethod: unknown input");
        AssertNull(NetworkConfig.ContentTypeKind.FromRawValue("invalid/type"), "ContentTypeKind: unknown input");
    }

    #endregion

    #region Reference Equality for Non-Equatable Types

    public void TestNonEquatableClassesUseIdentity()
    {
        {
            using var animal = TestLibFunctions.CreateAnimal("Rex", "Bark");
            using var otherAnimal = TestLibFunctions.CreateAnimal("Rex", "Bark");
            AssertTrue(animal.Equals(animal), "Animal: wrapper equals itself");
            AssertFalse(animal.Equals(otherAnimal), "Animal: equal fields leave distinct instances unequal");
            _ = animal.GetHashCode();
        }

        {
            using var resource = new UniqueResource(1);
            using var otherResource = new UniqueResource(1);
            AssertTrue(resource.Equals(resource), "UniqueResource: wrapper equals itself");
            AssertFalse(resource.Equals(otherResource), "UniqueResource: equal fields leave distinct instances unequal");
        }

        {
            using var props = new MutableProps(1, "A");
            using var otherProps = new MutableProps(1, "A");
            AssertTrue(props.Equals(props), "MutableProps: wrapper equals itself");
            AssertFalse(props.Equals(otherProps), "MutableProps: equal fields leave distinct instances unequal");
        }
    }

    #endregion

    #region Disposed Object Edge Cases

    public void TestDisposedAnimalRejectsSoundAccess()
    {
        var animal = TestLibFunctions.CreateAnimal("Test", "Moo");
        animal.Dispose();

        using var replacementSound = new SwiftString("NewSound");
        AssertThrows<ObjectDisposedException>(() => { _ = animal.Sound; }, "Disposed Animal: Sound getter");
        AssertThrows<ObjectDisposedException>(() => animal.Sound = replacementSound, "Disposed Animal: Sound setter");
    }

    public void TestDisposedMutablePropsRejectsNameAccess()
    {
        var props = new MutableProps(1, "Test");
        props.Dispose();

        using var replacementName = new SwiftString("New");
        AssertThrows<ObjectDisposedException>(() => { _ = props.Name; }, "Disposed MutableProps: Name getter");
        AssertThrows<ObjectDisposedException>(() => props.Name = replacementName, "Disposed MutableProps: Name setter");
    }

    public void TestDisposedResourceConsumeAfterDispose()
    {
        var resource = TestLibFunctions.CreateUniqueResource(10);
        resource.Dispose();

        AssertThrows<ObjectDisposedException>(() =>
        {
            _ = resource.Consume();
        }, "Consume after dispose throws");

        TestLogger.Info("Consume after dispose correctly throws");
    }

    #endregion

    #region SwiftSafeHandle.Zero Access

    public void TestZeroHandlePropertyAccessThrows()
    {
        // SwiftSafeHandle<T>.Zero is the default invalid handle.
        // Generated types initialize _payload to .Zero before the constructor
        // replaces it. We can't create a type with a .Zero handle directly
        // (no public default constructors), but we can simulate this by
        // disposing the handle — a disposed handle behaves identically to
        // a zero handle (both are invalid SafeHandles).
        //
        // This test verifies the contract: invalid handles produce
        // ObjectDisposedException on any property/method access.
        var animal = TestLibFunctions.CreateAnimal("ZeroTest", "Sound");

        // Verify the payload is valid before dispose
        AssertTrue(!animal.Payload.IsInvalid, "Payload is valid before dispose");

        // Dispose makes the handle invalid (equivalent to .Zero behavior)
        animal.Dispose();
        AssertTrue(animal.Payload.IsClosed, "Payload is closed after dispose");

        // All access paths should throw
        AssertThrows<ObjectDisposedException>(() => { _ = animal.Name; },
            "Zero/disposed handle: Name get throws");
        AssertThrows<ObjectDisposedException>(() => { animal.Name = new SwiftString("X"); },
            "Zero/disposed handle: Name set throws");
        AssertThrows<ObjectDisposedException>(() => { _ = animal.GetSpeak(); },
            "Zero/disposed handle: Speak() throws");
        AssertThrows<ObjectDisposedException>(() => { _ = animal.GetDescribe(); },
            "Zero/disposed handle: Describe() throws");

        TestLogger.Info("Zero/disposed handle access correctly throws on all paths");
    }

    // NOTE: "Static method after type metadata failure" is not testable in a
    // normal runtime environment. Type metadata is loaded lazily from the
    // native Swift library and cached permanently. To trigger a metadata
    // failure, we would need to corrupt or unload the native library, which
    // would crash the entire process rather than producing a catchable error.
    // This scenario is inherently untestable without process-level isolation.

    #endregion

    #region Validate Round-Trip Free Function

    public void TestLogLevelRoundTripRecognizesValidValues()
    {
        // ValidateLogLevelInvalidValues
        {
            // ValidateLogLevelRoundTrip should return false for invalid values
            AssertFalse(TestLibFunctions.ValidateLogLevelRoundTrip(""), "LogLevel invalid input: rejects the empty string");
            AssertFalse(TestLibFunctions.ValidateLogLevelRoundTrip("INVALID"), "LogLevel invalid input: rejects INVALID");
            AssertFalse(TestLibFunctions.ValidateLogLevelRoundTrip("[info]"), "LogLevel invalid input: rejects lowercase [info]");

        }

        // ValidateLogLevelAllValid
        {
            // All valid raw values should round-trip
            var validValues = new[] { "[DEBUG]", "[INFO]", "[WARN]", "[ERROR]", "[CRITICAL]" };
            foreach (var value in validValues)
            {
                AssertTrue(TestLibFunctions.ValidateLogLevelRoundTrip(value), $"LogLevel valid input {value}: round-trips");
            }

        }
    }

    #endregion
}
