// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Parameters;

/// <summary>
/// End-to-end gate for blittable Optional parameter decoding: a small blittable Optional
/// parameter (<c>Int32?</c>) is correctly DECODED when its enclosing method is lowered to a
/// <c>@_cdecl</c> wrapper. In the live generator both methods are claimed by
/// MethodWrapperEmitter (they compile to <c>_sbw_method_&lt;hash&gt;</c> wrappers), which always
/// maps params with <c>omitLabels: false</c>; the wrapper body decodes the optional via the tag
/// byte (<c>let nOpt: Int32? = n.advanced(by: 4).load(as: UInt8.self) == 0 ? n.load(as: Int32.self) : nil</c>)
/// and forwards <c>nOpt</c>. These round-trips therefore pass with no source change — they are
/// the durable runtime gate for the MethodWrapperEmitter decode path, NOT a reachable repro of
/// the fallback-branch defect. That defect lives in the <c>else if (useCdecl)</c> branch of
/// the two FALLBACK emitters (<c>ClosureEmitter.SwiftWrapper</c> /
/// <c>OptionalPointerWrapperEmitter</c>), which only run when MethodWrapperEmitter has NOT
/// claimed the method (<c>!UsesWrapperLibrary</c>) — unreachable by any compilable Swift shape
/// today, hence latent. That latent branch (previously <c>omitLabels: true</c>, which would
/// forward a bare <c>UnsafeRawPointer</c> and strip the wrapper) is hardened and pinned directly
/// by the emitter unit tests in <c>OptionalPointerWrapperTests</c>.
///
/// Two method shapes are covered: a closure-bearing method
/// (<c>addOptionalWithClosure</c>) and a large-optional-bearing method
/// (<c>addOptionalWithLargeOptional</c>, with a large <c>BigPoint?</c>). Each is round-tripped
/// with a non-nil value (proves the optional decoded to the right value, not garbage) and with
/// nil (proves the decoded nil-branch). Neither callback carries a <c>SwiftError*</c>, so both
/// run on simulator (Mono JIT) and device (NativeAOT).
/// </summary>
public class BlittableOptionalCdeclWrapperTests : TestBase
{
    public BlittableOptionalCdeclWrapperTests(TestResults results) : base(results) { }

    public void TestAddOptionalWithClosure_NonNil_DecodesValue()
    {
        var box = new BlittableOptionalBox(10);
        int someCallbacks = 0;
        int nilCallbacks = 0;

        var someResult = box.AddOptionalWithClosure(42, () => someCallbacks++);
        AssertEqual(52, someResult, "Closure route decodes Some(42) and adds it to the seed");
        AssertEqual(1, someCallbacks, "Closure route invokes the Some callback exactly once");

        var nilResult = box.AddOptionalWithClosure(null, () => nilCallbacks++);
        AssertEqual(9, nilResult, "Closure route decodes nil and subtracts one from the seed");
        AssertEqual(1, nilCallbacks, "Closure route invokes the nil callback exactly once");
        AssertEqual(1, someCallbacks, "Nil call does not invoke the previous Some callback again");
    }

    public void TestAddOptionalWithLargeOptional_NonNil_DecodesValue()
    {
        var box = new BlittableOptionalBox(10);
        // The wrapper widens BigPoint? to a pointer and still decodes the adjacent Int32?.
        AssertEqual(58, box.AddOptionalWithLargeOptional(42, new BigPoint(1, 2, 3)),
            "Both supplied values are decoded");
        AssertEqual(9, box.AddOptionalWithLargeOptional(null, null),
            "Both nil optional tags are decoded");
        AssertEqual(69, box.AddOptionalWithLargeOptional(null, new BigPoint(10, 20, 30)),
            "Small nil tag does not interfere with the supplied large value");
    }
}
