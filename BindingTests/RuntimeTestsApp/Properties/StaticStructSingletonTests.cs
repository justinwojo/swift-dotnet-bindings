// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Properties;

/// <summary>
/// Tests for struct types with static singleton instances and instance methods.
/// Covers EncodingConfig: static Standard/Compact/Minimal, blittable MaxLength,
/// string FormatName, bool IsWithinLimit, and custom construction.
/// </summary>
public class StaticStructSingletonTests : TestBase
{
    public StaticStructSingletonTests(TestResults results) : base(results) { }

    #region Tier 1 — Blittable Property Access on Static Singletons

    public void TestEncodingSingletonsExposeDistinctConfigurations()
    {
        var lengths = new HashSet<int>();
        foreach (var (name, config) in new[]
        {
            ("Standard", EncodingConfig.Standard),
            ("Compact", EncodingConfig.Compact),
            ("Minimal", EncodingConfig.Minimal),
        })
        {
            int max = config.MaxLength;
            AssertTrue(max > 0, $"EncodingConfig.{name}: maximum length is positive");
            AssertTrue(lengths.Add(max), $"EncodingConfig.{name}: maximum length is distinct");
            AssertTrue(config.FormatName.Length > 0, $"EncodingConfig.{name}: format name");
            AssertTrue(config.IsWithinLimit(max - 1), $"EncodingConfig.{name}: accepts below limit");
            AssertTrue(config.IsWithinLimit(max), $"EncodingConfig.{name}: accepts at limit");
            AssertFalse(config.IsWithinLimit(max + 1), $"EncodingConfig.{name}: rejects above limit");
        }
    }

    public void TestCustomEncodingConfiguration()
    {
        var config = new EncodingConfig("Custom", 256);
        AssertEqual(256, config.MaxLength, "Custom configuration: maximum length");
        AssertEqual("Custom", config.FormatName.ToString(), "Custom configuration: format name");
        AssertTrue(config.IsWithinLimit(255), "Custom configuration: accepts below limit");
        AssertTrue(config.IsWithinLimit(256), "Custom configuration: accepts at limit");
        AssertFalse(config.IsWithinLimit(257), "Custom configuration: rejects above limit");
    }

    #endregion

    #region Pass 2 — U1: Static Constants Struct (Constants)

    public void TestConstants()
    {
        AssertEqual("SwiftApp", Constants.AppName, "Constants.AppName");
        AssertEqual("1.0.0", Constants.Version, "Constants.Version");
        AssertEqual(3, Constants.MaxRetries, "Constants.MaxRetries");
        AssertEqual(30.0, Constants.TimeoutSeconds, "Constants.TimeoutSeconds");
    }

    #endregion

    #region Pass 2 — U2: Multiple Typed Static Props (AppConfig)

    public void TestStaticAppConfigRoundTrip()
    {
        var original = (AppConfig.DebugMode, AppConfig.LogLevel, AppConfig.AppTitle.ToString(), AppConfig.MaxItems);
        try
        {
            SetAndReadAppConfig(false, 0, "Default", 100, "default values");
            SetAndReadAppConfig(true, 3, "Mutation", 50, "mutated values");
        }
        finally
        {
            (AppConfig.DebugMode, AppConfig.LogLevel, AppConfig.AppTitle, AppConfig.MaxItems) = original;
        }

        void SetAndReadAppConfig(bool debug, int logLevel, string title, int maxItems, string scenario)
        {
            AppConfig.DebugMode = debug;
            AppConfig.LogLevel = logLevel;
            AppConfig.AppTitle = title;
            AppConfig.MaxItems = maxItems;
            AssertEqual(debug, AppConfig.DebugMode, $"AppConfig {scenario}: DebugMode");
            AssertEqual(logLevel, AppConfig.LogLevel, $"AppConfig {scenario}: LogLevel");
            AssertEqual(title, AppConfig.AppTitle.ToString(), $"AppConfig {scenario}: AppTitle");
            AssertEqual(maxItems, AppConfig.MaxItems, $"AppConfig {scenario}: MaxItems");
        }
    }

    #endregion
}
