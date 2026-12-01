// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System;
using System.Linq;
using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Marshalling;

/// <summary>
/// Enum cases a library retires (<c>@available(*, unavailable, renamed:)</c>) or withholds on one
/// platform (<c>@available(iOS, unavailable)</c>, which Mac Catalyst inherits). Swift refuses to name
/// such a case, so a wrapper naming one does not compile and once took the whole library binding
/// with it. The binding now leaves the case out and keeps every other case bound; these tests cross
/// the remaining cases both ways and check the retired ones are no published member. Each Swift
/// function names the case it holds, so a crossing that picked the wrong case answers with the wrong
/// name. Fixture: Enums/UnavailableEnumCases.swift.
/// </summary>
public class UnavailableEnumCaseTests : TestBase
{
    public UnavailableEnumCaseTests(TestResults results) : base(results) { }

    /// <summary>True where the fixture's <c>@available(iOS, unavailable)</c> case is withheld.</summary>
    private static bool PlatformWithholdsDesktopCases => OperatingSystem.IsIOS();

    #region A payload-free enum

    public void TestTheRetiredCasesAreNoPublishedMember()
    {
        var names = Enum.GetNames(typeof(RetiredCaseSignal));
        AssertTrue(names.Contains("Green") && names.Contains("Red"), $"the available cases are bound (got {string.Join(",", names)})");
        AssertFalse(names.Contains("Go"), "the case retired on every platform is no member");
        AssertEqual(!PlatformWithholdsDesktopCases, names.Contains("DesktopOnly"),
            "the case withheld on iOS is a member only where Swift can name it");
    }

    public void TestTheRemainingCasesCrossAsThemselves()
    {
        AssertEqual("green", Functions.RetiredCaseSignalName(RetiredCaseSignal.Green), "argument Green");
        AssertEqual("red", Functions.RetiredCaseSignalName(RetiredCaseSignal.Red), "argument Red");
        AssertEqual(RetiredCaseSignal.Red, Functions.GetRetiredCaseSignalRed(), "return Red");
        AssertEqual(RetiredCaseSignal.Green, Functions.RetiredCaseSignalEcho(RetiredCaseSignal.Green), "echo Green");
        AssertEqual(RetiredCaseSignal.Red, Functions.RetiredCaseSignalEcho(RetiredCaseSignal.Red), "echo Red");
    }

    public void TestTheRemainingCasesCrossInsideOptionalsAndArrays()
    {
        AssertEqual((RetiredCaseSignal?)RetiredCaseSignal.Green, Functions.RetiredCaseSignalOptional(true), "Optional Green");
        AssertEqual((RetiredCaseSignal?)null, Functions.RetiredCaseSignalOptional(false), "Optional nil");
        AssertEqual("red,green,red",
            Functions.RetiredCaseSignalNames(new[] { RetiredCaseSignal.Red, RetiredCaseSignal.Green, RetiredCaseSignal.Red }),
            "array argument");
        var pair = Functions.GetRetiredCaseSignalPair();
        AssertEqual(2, pair.Count, "array return count");
        AssertEqual(RetiredCaseSignal.Red, pair[0], "array return [0]");
        AssertEqual(RetiredCaseSignal.Green, pair[1], "array return [1]");
    }

    #endregion

    #region An enum with payload cases

    public void TestTheRemainingFactoriesBuildTheirCases()
    {
        using var started = RetiredPayloadEvent.Started(7);
        AssertEqual("started:7", Functions.RetiredPayloadEventName(started), "Started factory");
        using var named = RetiredPayloadEvent.Named("door");
        AssertEqual("named:door", Functions.RetiredPayloadEventName(named), "Named factory");
        AssertEqual("idle", Functions.RetiredPayloadEventName(RetiredPayloadEvent.Idle), "Idle constant");
    }

    public void TestTheRemainingReadersReadTheirCases()
    {
        using var fromSwift = Functions.RetiredPayloadEventStarted(42);
        AssertEqual(RetiredPayloadEvent.CaseTag.Started, fromSwift.Tag, "the Swift-built case is Started");
        AssertTrue(fromSwift.TryGetStarted(out var n), "TryGetStarted reads it");
        AssertEqual((nint)42, n, "the payload");
        AssertFalse(fromSwift.TryGetNamed(out _), "it is no other case");
        AssertEqual(RetiredPayloadEvent.CaseTag.Idle, RetiredPayloadEvent.Idle.Tag, "Idle's tag");
    }

    public void TestTheRetiredCasesHaveNoFactoryReaderOrTag()
    {
        var type = typeof(RetiredPayloadEvent);
        AssertNull(type.GetMethod("Begun"), "no factory for the retired case");
        AssertNull(type.GetMethod("TryGetBegun"), "no reader for the retired case");
        var tags = Enum.GetNames(typeof(RetiredPayloadEvent.CaseTag));
        AssertFalse(tags.Contains("Begun"), "no tag for the retired case");
        AssertEqual(!PlatformWithholdsDesktopCases, type.GetMethod("DesktopOpened") != null,
            "the case withheld on iOS has a factory only where Swift can name it");
        AssertEqual(!PlatformWithholdsDesktopCases, tags.Contains("DesktopOpened"),
            "the case withheld on iOS has a tag only where Swift can name it");
    }

    #endregion
}
