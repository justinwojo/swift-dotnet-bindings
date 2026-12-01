// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using Swift;
using Swift.Runtime;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Initializers;

/// <summary>
/// Tests for BasicInit, ConvenienceInit, SafeDiv (failable), NonEmptyString (failable),
/// RangedInt (failable), and ValidatedConfig (throwing) initializer patterns.
/// </summary>
public class InitializerTests : TestBase
{
    public InitializerTests(TestResults results) : base(results) { }

    #region BasicInit (Frozen Struct — Multiple Overloads)

    public void TestBasicInitDefault()
    {
        var defaulted = new BasicInit();
        AssertEqual(0, defaulted.X, "BasicInit(): X");
        AssertEqual(0, defaulted.Y, "BasicInit(): Y");

        var single = new BasicInit(42);
        AssertEqual(42, single.X, "BasicInit(42): X");
        AssertEqual(42, single.Y, "BasicInit(42): Y defaults to X");

        var pair = new BasicInit(10, 20);
        AssertEqual(10, pair.X, "BasicInit(10, 20): X");
        AssertEqual(20, pair.Y, "BasicInit(10, 20): Y");
    }

    #endregion

    #region ConvenienceInit (Class)

    public void TestConvenienceInitDesignated()
    {
        using var designated = new ConvenienceInit("test", 42);
        AssertEqual("test", designated.Name.ToString(), "ConvenienceInit(test, 42): name");
        AssertEqual(42, designated.Value, "ConvenienceInit(test, 42): value");

        using var nameOnly = new ConvenienceInit("nameonly");
        AssertEqual("nameonly", nameOnly.Name.ToString(), "ConvenienceInit(name only): name");
        AssertEqual(0, nameOnly.Value, "ConvenienceInit(name only): default value");

        using var valueOnly = new ConvenienceInit(99);
        AssertEqual("unnamed", valueOnly.Name.ToString(), "ConvenienceInit(value only): default name");
        AssertEqual(99, valueOnly.Value, "ConvenienceInit(value only): value");

        using var defaulted = new ConvenienceInit();
        AssertEqual("default", defaulted.Name.ToString(), "ConvenienceInit(): default name");
        AssertEqual(-1, defaulted.Value, "ConvenienceInit(): default value");
    }

    #endregion

    #region SafeDiv (Failable Frozen Struct — TryCreate)

    public void TestSafeDivSuccess()
    {
        var ok = SafeDiv.TryCreate(10, 3, out var div);
        AssertTrue(ok, "SafeDiv.TryCreate(10, 3): succeeds");
        AssertEqual(10, div.Numerator, "SafeDiv.TryCreate(10, 3): numerator");
        AssertEqual(3, div.Denominator, "SafeDiv.TryCreate(10, 3): denominator");
        AssertApproxEqual(3.333, div.Result, 0.01, "SafeDiv.TryCreate(10, 3): quotient");
        AssertFalse(SafeDiv.TryCreate(10, 0, out _), "SafeDiv.TryCreate(10, 0): nil for zero denominator");
    }

    #endregion

    #region NonEmptyString (Failable Class-Projected Struct — TryCreate)

    public void TestNonEmptyStringSuccess()
    {
        AssertTrue(NonEmptyString.TryCreate("café", out var nonempty), "NonEmptyString(café): succeeds");
        using (nonempty)
        {
            AssertNotNull(nonempty, "NonEmptyString(café): projected value");
            AssertEqual("café", nonempty.Value, "NonEmptyString(café): stored text");
            AssertEqual(4, nonempty.Length, "NonEmptyString(café): Swift grapheme count");
        }

        AssertFalse(NonEmptyString.TryCreate("", out var empty), "NonEmptyString(empty): reports nil");
        AssertNull(empty, "NonEmptyString(empty): no projected value");
    }

    #endregion

    #region RangedInt (Failable Frozen Struct — TryCreate)

    public void TestRangedIntSuccess()
    {
        foreach (var (value, expected) in new[] { (0, false), (1, true), (5, true), (10, true), (11, false) })
        {
            var created = RangedInt.TryCreate(value, 1, 10, out var ranged);
            AssertEqual(expected, created, $"RangedInt({value}, 1, 10): constructed");
            if (expected)
            {
                AssertEqual(value, ranged.Value, $"RangedInt({value}, 1, 10): value");
                AssertEqual(1, ranged.Min, $"RangedInt({value}, 1, 10): minimum");
                AssertEqual(10, ranged.Max, $"RangedInt({value}, 1, 10): maximum");
            }
        }
    }

    #endregion

    #region ValidatedConfig (Throwing Init)

    public void TestValidatedConfigSuccess()
    {
        using var config = new ValidatedConfig("myapp", 30);
        AssertEqual("myapp", config.Name.ToString(), "Name preserved on valid config");
        AssertEqual(30, config.Timeout, "Timeout preserved on valid config");
    }

    public void TestValidatedConfigRejectsEmptyNameAndNegativeTimeout()
    {
        foreach (var (name, timeout, expectedError) in new[]
        {
            ("", 30, ConfigError.EmptyName),
            ("myapp", -1, ConfigError.InvalidTimeout),
        })
        {
            var label = $"ValidatedConfig(\"{name}\", {timeout})";
            try
            {
                using var config = new ValidatedConfig(name, timeout);
            }
            catch (SwiftException<ConfigError> error)
            {
                AssertEqual(expectedError, error.Error, $"{label}: Swift error case");
                continue;
            }
            throw new AssertionException($"{label}: expected {expectedError}");
        }
    }

    #endregion

    #region AccessConfiguration (Failable CLASS — direct nullable-pointer return)

    public void TestAccessConfigurationSuccess()
    {
        // Failable initializer on a pure-Swift reference type with a collection + enum param.
        // The allocating init returns Optional<Self> as a single nullable class pointer (NOT an
        // indirect result buffer), so TryCreate must read a plain IntPtr with no resultPtr shift.
        var ok = AccessConfiguration.TryCreate(
            new[] { "public_profile", "email" },
            TrackingPreference.Limited,
            out var config);
        AssertTrue(ok, "AccessConfiguration.TryCreate succeeds for a non-empty permission list");
        AssertNotNull(config, "successful TryCreate yields a non-null instance");
        AssertEqual(2, config!.PermissionCount, "PermissionCount reflects the constructor collection");
        AssertEqual("public_profile", config.Permission(0), "First permission round-trips");
        AssertEqual("email", config.Permission(1), "Second permission round-trips");
        AssertEqual(TrackingPreference.Limited, config.Tracking, "Enum argument round-trips");
        config.Dispose();

        AssertFalse(AccessConfiguration.TryCreate(Array.Empty<string>(), TrackingPreference.Disabled, out var empty),
            "AccessConfiguration(empty permissions): reports nil");
        AssertNull(empty, "AccessConfiguration(empty permissions): no projected instance");
    }

    #endregion

    #region NamedToken (Failable NSObject-rooted CLASS — ObjC ARC release)

    public void TestNamedTokenSuccess()
    {
        // Same direct nullable-pointer return convention as AccessConfiguration, but the instance
        // is NSObject-rooted, so its lifetime is governed by ObjC ARC (DangerousRelease) — confirms
        // the wrapped failable-class path round-trips for the ObjC-rooted release flavor too.
        var ok = NamedToken.TryCreate("session", out var token);
        AssertTrue(ok, "NamedToken.TryCreate succeeds for a non-empty label");
        AssertNotNull(token, "successful TryCreate yields a non-null NSObject-rooted instance");
        AssertEqual("session", token!.Label.ToString(), "Label round-trips after construction");
        token.Dispose();

        AssertFalse(NamedToken.TryCreate("", out var empty), "NamedToken(empty label): reports nil");
        AssertNull(empty, "NamedToken(empty label): no projected instance");
    }

    #endregion

    #region ConstLiteralBox (_const-parameter init filter)

    // The wrapper-emit filter must drop @_cdecl wrappers for `_const` inits
    // (the wrapper passes a runtime variable through and Swift rejects it).
    // The regular (Int32, Int32) init must still get a wrapper and round-trip.
    // Type compilation is the primary gate — without the filter, the Wrapper.swift
    // file would fail to compile with "expect a compile-time constant literal".
    public void TestConstLiteralBoxRegularInitReachable()
    {
        var box = new ConstLiteralBox(3, 11);
        AssertEqual(3, (int)box.Lo, "Regular init sets Lo");
        AssertEqual(11, (int)box.Hi, "Regular init sets Hi");
    }

    #endregion
}
