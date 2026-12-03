// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// The call-pinning replay: a wrapper that leaves defaulted arguments out must still reach the
/// declaration it was generated for, never a same-named sibling that Swift ranks higher.
/// </summary>
public class SwiftOverloadCallPinningTests
{
    [Fact]
    public void ReducedCall_PinsTheDisfavoredOverloadAndLeavesTheFavoredOneUnchanged()
    {
        // @_disfavoredOverload create(grid:ifNotExists:using:) beside the favored
        // create(grid:options:using:). Leaving ifNotExists out makes the call create(grid:using:),
        // which the favored sibling also accepts and therefore wins. Writing the default out keeps
        // the call on the target with the value Swift would have supplied.
        var target = Method("create", disfavored: true,
            Arg("grid", "Swift.String"), Arg("ifNotExists", "Swift.Bool", "false"), Arg("using", "τ_0_0", generic: true));
        var favored = Method("create", disfavored: false,
            Arg("grid", "Swift.String"), Arg("options", "TestLib.Options", "[]"), Arg("using", "τ_0_0", generic: true));
        Host(target, favored);

        var plan = SwiftOverloadCallPinning.Plan(target, arg => !arg.IsGeneric, typeDatabase: null);

        Assert.False(plan.IsRefused);
        Assert.Equal("ifNotExists: false", plan.PinFor(target.CSSignature[2]));
        Assert.Equal(1, plan.PinCount);

        var favoredPlan = SwiftOverloadCallPinning.Plan(favored, arg => !arg.IsGeneric, typeDatabase: null);
        Assert.False(favoredPlan.IsRefused, "favored overload");
        Assert.Equal(0, favoredPlan.PinCount);
    }

    [Fact]
    public void SiblingNeedingFewerDefaults_UnspellableDefault_RefusesAndNamesTheSibling()
    {
        // describe(a:b:) with b = Config() leaves describe(a:), which describe(a:) matches with no
        // defaults at all and so wins. Config() is not a literal the wrapper can repeat, so nothing
        // steers the call back: the plan is refused and names the declaration that would run.
        var target = Method("describe", disfavored: false,
            Arg("a", "Swift.Int"), Arg("b", "Swift.Int", "Config()"));
        var shorter = Method("describe", disfavored: false, Arg("a", "Swift.Int"));
        Host(target, shorter);

        var plan = SwiftOverloadCallPinning.Plan(target, _ => true, typeDatabase: null);

        Assert.True(plan.IsRefused);
        Assert.Equal("describe(a:)", plan.WinningSibling);
    }

    [Fact]
    public void SiblingNeedingMoreDefaults_TargetStillWins()
    {
        // Both take describe(a:), but the sibling fills two defaults to the target's one; with the
        // same argument types Swift picks the target.
        var target = Method("describe", disfavored: false,
            Arg("a", "Swift.Int"), Arg("b", "Swift.Int", "Config()"));
        var longer = Method("describe", disfavored: false,
            Arg("a", "Swift.Int"), Arg("b", "Swift.String", "\"\""), Arg("c", "Swift.Int", "0"));
        Host(target, longer);

        var plan = SwiftOverloadCallPinning.Plan(target, _ => true, typeDatabase: null);

        Assert.False(plan.IsRefused);
        Assert.Equal(0, plan.PinCount);
    }

    [Fact]
    public void SiblingWithTheSameRequiredArguments_TieIsBrokenByTheSpellableDefault()
    {
        // describe(a:flag:) with flag = true beside describe(a:): omitting flag leaves a call the
        // sibling matches with no defaults, so the plan writes `flag: true` out — the one argument
        // the sibling cannot take.
        var target = Method("describe", disfavored: false,
            Arg("a", "Swift.Int"), Arg("flag", "Swift.Bool", "true"));
        var sibling = Method("describe", disfavored: false, Arg("a", "Swift.Int"));
        Host(target, sibling);

        var plan = SwiftOverloadCallPinning.Plan(target, _ => true, typeDatabase: null);

        Assert.False(plan.IsRefused);
        Assert.Equal("flag: true", plan.PinFor(target.CSSignature[2]));
    }

    [Fact]
    public void DebugParameter_RecordedMagicLiteral_IsPinned()
    {
        // log(_:file:line:) beside log(_:): a wrapper drops the debug parameters, and log(_:) then
        // wins. A written-out #file evaluates at the wrapper's call exactly as the omitted default.
        var file = Arg("file", "Swift.StaticString", "#file");
        var line = Arg("line", "Swift.UInt", "#line");
        var target = Method("log", disfavored: false, Arg("", "Swift.String"), file, line);
        var plain = Method("log", disfavored: false, Arg("", "Swift.String"));
        Host(target, plain);

        var plan = SwiftOverloadCallPinning.Plan(target, DefaultParameterOverloadEmitter.IsDebugParameter, typeDatabase: null);

        Assert.False(plan.IsRefused);
        Assert.Equal("file: #file", plan.PinFor(file));
        Assert.Null(plan.PinFor(line));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("#line")]
    [InlineData("#column")]
    public void DebugParameter_DefaultNotRepeatable_Refuses(string? recordedDefault)
    {
        // An unrecorded default may be anything, and a written-out #line or #column evaluates at its
        // own token rather than at the call; neither can stand in for the omitted default.
        var column = Arg("column", "Swift.UInt", recordedDefault, hasDefault: true);
        var target = Method("log", disfavored: false, Arg("", "Swift.String"), column);
        var plain = Method("log", disfavored: false, Arg("", "Swift.String"));
        Host(target, plain);

        var plan = SwiftOverloadCallPinning.Plan(target, DefaultParameterOverloadEmitter.IsDebugParameter, typeDatabase: null);

        Assert.True(plan.IsRefused);
    }

    [Fact]
    public void DebugParameterShim_CallWouldReachSibling_MemberIsDeclined()
    {
        // The debug-parameter shim is the member's only route once installed, so a refused call is
        // reported to the caller, which declines the member before installing it.
        var target = Method("log", disfavored: false, Arg("", "Swift.String"), Arg("line", "Swift.UInt", null, hasDefault: true));
        var plain = Method("log", disfavored: false, Arg("", "Swift.String"));
        Host(target, plain);

        Assert.Equal("log(_:)", DefaultParameterOverloadEmitter.DebugParamCallWinner(target, typeDatabase: null));
    }

    [Fact]
    public void PinThatLetsAnotherSiblingIn_IsNotAPlan()
    {
        // Disfavored make(x:a:b:) beside favored make(x:) and make(x:a:). Spelling out only `a`
        // rules out make(x:) but turns the call into make(x:a:), which the favored make(x:a:) takes
        // with no defaults. Spelling out `b` rules out both.
        var a = Arg("a", "Swift.Int", "0");
        var b = Arg("b", "Swift.Bool", "false");
        var target = Method("make", disfavored: true, Arg("x", "τ_0_0", generic: true), a, b);
        var shortest = Method("make", disfavored: false, Arg("x", "τ_0_0", generic: true));
        var middle = Method("make", disfavored: false, Arg("x", "τ_0_0", generic: true), Arg("a", "Swift.Int"));
        Host(target, shortest, middle);

        var plan = SwiftOverloadCallPinning.Plan(target, arg => !arg.IsGeneric, typeDatabase: null);

        Assert.False(plan.IsRefused);
        Assert.Equal("b: false", plan.PinFor(b));
        Assert.Equal(1, plan.PinCount);
    }

    [Fact]
    public void PinnedLiteral_SiblingTakingItAtAnotherType_StillCompetes()
    {
        // Disfavored set(t:value: Float = 0) beside favored set(t:value: Int = 0). A written-out
        // `value: 0` is an integer literal both accept, and Swift picks the favored Int one, so the
        // literal rules nothing out and the call is refused.
        var target = Method("set", disfavored: true, Arg("t", "τ_0_0", generic: true), Arg("value", "Swift.Float", "0"));
        var favored = Method("set", disfavored: false, Arg("t", "τ_0_0", generic: true), Arg("value", "Swift.Int", "0"));
        Host(target, favored);

        var plan = SwiftOverloadCallPinning.Plan(target, arg => !arg.IsGeneric, typeDatabase: null);

        Assert.True(plan.IsRefused);
    }

    [Fact]
    public void PassedArgumentOfAnotherType_SiblingThatMayConvertIt_StillCompetes()
    {
        // Disfavored use(t:x: Derived, flag: = false) beside favored use(t:x: Base). The model
        // cannot rule out a conversion from Derived to Base, so the sibling must be ruled out by the
        // spelled-out `flag`.
        var flag = Arg("flag", "Swift.Bool", "false");
        var target = Method("use", disfavored: true, Arg("t", "τ_0_0", generic: true), Arg("x", "TestLib.Derived"), flag);
        var favored = Method("use", disfavored: false, Arg("t", "τ_0_0", generic: true), Arg("x", "TestLib.Base"));
        Host(target, favored);

        var plan = SwiftOverloadCallPinning.Plan(target, arg => !arg.IsGeneric, typeDatabase: null);

        Assert.Equal("flag: false", plan.PinFor(flag));
    }

    [Fact]
    public void SiblingWithTheSamePrintedName_OwnDefaultIsSpelled()
    {
        // Two independent describe(a:b:) overloads with their own defaults. The parser keys each
        // overload's defaults by its parameter types, so the recorded `b` default is the target's own
        // and may be written out: `b: true` rules out both siblings (the shorter one has no `b`, and
        // the other one's `b` is a String), where the call left short would reach describe(a:).
        var target = Method("describe", disfavored: false, Arg("a", "Swift.Int"), Arg("b", "Swift.Bool", "true"));
        var samePrinted = Method("describe", disfavored: false, Arg("a", "Swift.Int"), Arg("b", "Swift.String", "\"\""));
        var shorter = Method("describe", disfavored: false, Arg("a", "Swift.Int"));
        Host(target, samePrinted, shorter);

        var plan = SwiftOverloadCallPinning.Plan(target, arg => arg.HasDefaultArg, typeDatabase: null);

        Assert.False(plan.IsRefused, $"refused for {plan.WinningSibling}");
        Assert.Equal("b: true", plan.PinFor(target.CSSignature[2]));
    }

    [Fact]
    public void SiblingWithTheSamePrintedName_DefaultThatCannotSettleIt_StillRefuses()
    {
        // The sibling differs only in its result and its own default, so it takes `b: true` exactly
        // as the target does: no spelled default keeps the call off it.
        var target = Method("describe", disfavored: false, Arg("a", "Swift.Int"), Arg("b", "Swift.Bool", "true"));
        var rival = Method("describe", disfavored: false, Arg("a", "Swift.Int"), Arg("b", "Swift.Bool", "false"));
        rival.CSSignature[0] = Arg("", "Swift.String");
        Host(target, rival);

        var plan = SwiftOverloadCallPinning.Plan(target, arg => arg.HasDefaultArg, typeDatabase: null);

        Assert.True(plan.IsRefused);
    }

    [Fact]
    public void SiblingDifferingOnlyInAnOmittedDefaultsType_ReducedCallIsAmbiguous_Refused()
    {
        // annotate(_:note: Int32 = 0, t1:) beside annotate(_:note: String = "auto", t1:). Swift itself
        // rejects `annotate(subject)` as ambiguous, so a reduced binding has no meaning of its own: a
        // spelled `note: 0` would compile, but only by picking one of two equal readings. Refused.
        var target = Method("annotate", disfavored: false,
            Arg("", "Swift.String"), Arg("note", "Swift.Int32", "0"), Arg("t1", "Swift.String", "String(repeating: \"a\", count: 1)"));
        var twin = Method("annotate", disfavored: false,
            Arg("", "Swift.String"), Arg("note", "Swift.String", "\"auto\""), Arg("t1", "Swift.String", "String(repeating: \"a\", count: 1)"));
        Host(target, twin);

        var plan = SwiftOverloadCallPinning.Plan(target, arg => arg.HasDefaultArg, typeDatabase: null);

        Assert.True(plan.IsRefused);
        Assert.True(plan.IsAmbiguous);
        Assert.Equal(SwiftOverloadCallPinning.Describe(twin), plan.WinningSibling);
    }

    [Fact]
    public void SiblingWithOtherDefaultedLabels_ReducedCallIsAmbiguous_Refused()
    {
        // f(_:a: Int = 0) beside f(_:b: Int = 0): `f(1)` fits both equally, and Swift rejects it.
        var target = Method("f", disfavored: false, Arg("", "Swift.Int"), Arg("a", "Swift.Int", "0"));
        var twin = Method("f", disfavored: false, Arg("", "Swift.Int"), Arg("b", "Swift.Int", "0"));
        Host(target, twin);

        var plan = SwiftOverloadCallPinning.Plan(target, arg => arg.HasDefaultArg, typeDatabase: null);

        Assert.True(plan.IsAmbiguous);
    }

    [Fact]
    public void OmittingOnlySomeDefaults_KeptArgumentTellsTheTwinsApart_IsNotAmbiguous()
    {
        // The same annotate pair, with `note` passed: `annotate(subject, note: n, …)` reaches one
        // declaration by the type of `note`, so the trim omitting only `t1` is unaffected.
        var target = Method("annotate", disfavored: false,
            Arg("", "Swift.String"), Arg("note", "Swift.Int32", "0"), Arg("t1", "Swift.String", "String(repeating: \"a\", count: 1)"));
        var twin = Method("annotate", disfavored: false,
            Arg("", "Swift.String"), Arg("note", "Swift.String", "\"auto\""), Arg("t1", "Swift.String", "String(repeating: \"a\", count: 1)"));
        Host(target, twin);

        var plan = SwiftOverloadCallPinning.Plan(target, arg => arg.Name == "t1", typeDatabase: null);

        Assert.False(plan.IsAmbiguous);
    }

    [Fact]
    public void TwoShorterSiblingsTiedWithEachOther_ReducedCallIsAmbiguous_Refused()
    {
        // f(_:note: Bool = false, t1:) beside f(_:tag: Int32 = 0) and f(_:tag: String = ""): the two
        // `tag` overloads need one default each, fewer than the target's two, and tie with each
        // other, so Swift rejects `f(subject)`. Spelling `note: false` would reach the target, but the
        // reduced binding would stand for a call Swift refuses.
        var target = Method("f", disfavored: false,
            Arg("", "Swift.String"), Arg("note", "Swift.Bool", "false"), Arg("t1", "Swift.String", "compute()"));
        var intTag = Method("f", disfavored: false, Arg("", "Swift.String"), Arg("tag", "Swift.Int32", "0"));
        var stringTag = Method("f", disfavored: false, Arg("", "Swift.String"), Arg("tag", "Swift.String", "\"\""));
        Host(target, intTag, stringTag);

        var plan = SwiftOverloadCallPinning.Plan(target, arg => arg.HasDefaultArg, typeDatabase: null);

        Assert.True(plan.IsAmbiguous);
        Assert.Contains(plan.WinningSibling, new[] { SwiftOverloadCallPinning.Describe(intTag), SwiftOverloadCallPinning.Describe(stringTag) });
    }

    [Fact]
    public void GenericTwinsOfOneSignature_ReducedCallIsAmbiguous_Refused()
    {
        // fetch<T: P>(_:note: Bool = false, tail:) beside fetch<T: P>(_:note: Int32 = seed(), tail:):
        // the passed `T` is the same type in both, so `fetch(value)` is ambiguous.
        GenericArgumentDecl TypeParameter() => new("τ_0_0", "T",
            new List<GenericParameterConformance> { new(["τ_0_0"], SwiftTypeName.FromModuleQualifiedName("TestLib.P"), ConformanceKind.Protocol) },
            new List<GenericParameterConformance>());
        MethodDecl Fetch(string noteType, string noteDefault) => Method("fetch", disfavored: false,
            Arg("", "τ_0_0", generic: true), Arg("note", noteType, noteDefault), Arg("tail", "Swift.String", "compute()")) with
        {
            GenericParameters = new List<GenericArgumentDecl> { TypeParameter() },
            RawGenericSig = "<τ_0_0 where τ_0_0 : TestLib.P>",
        };
        var target = Fetch("Swift.Bool", "false");
        var twin = Fetch("Swift.Int32", "seed()");
        Host(target, twin);

        var plan = SwiftOverloadCallPinning.Plan(target, arg => arg.HasDefaultArg, typeDatabase: null);

        Assert.True(plan.IsAmbiguous);
        Assert.Equal(SwiftOverloadCallPinning.Describe(twin), plan.WinningSibling);
    }

    [Fact]
    public void TwinUnavailableOnThePlatform_TakesNoCall_TargetIsPinned()
    {
        // f(_:a: Int = 0, tail:) beside an iOS-unavailable f(_:b: Int = 0, tail:): an iOS build
        // reaches only the target, so its trim keeps the `a: 0` pin.
        var a = Arg("a", "Swift.Int", "0");
        var target = Method("f", disfavored: false, Arg("", "Swift.Int"), a, Arg("tail", "Swift.String", "compute()"));
        var unavailable = Method("f", disfavored: false, Arg("", "Swift.Int"), Arg("b", "Swift.Int", "0"), Arg("tail", "Swift.String", "compute()"));
        unavailable.AvailabilityAnnotations = new List<AvailabilityAnnotation>
        {
            new("iOS", null, null, null, IsUnconditionallyDeprecated: false, IsUnconditionallyUnavailable: true, null, null),
        };
        Host(target, unavailable);

        var plan = SwiftOverloadCallPinning.Plan(target, arg => arg.HasDefaultArg, typeDatabase: null);

        Assert.False(plan.IsRefused);
        Assert.Equal("a: 0", plan.PinFor(a));
    }

    [Fact]
    public void FavoredSiblingOutranksDisfavoredTwins_IsNotAmbiguous()
    {
        // Disfavored f(_:a: Int = 0, tail:) and f(_:b: Int = 0, tail:) beside a favored inherited
        // f(_:c: Int = 0): Swift takes the favored one for `f(1)`, so the twins' tie does not make the
        // call ambiguous, and the target's trim pins `a: 0` to stay on the target.
        var a = Arg("a", "Swift.Int", "0");
        var target = Method("f", disfavored: true, Arg("", "Swift.Int"), a, Arg("tail", "Swift.String", "compute()"));
        var twin = Method("f", disfavored: true, Arg("", "Swift.Int"), Arg("b", "Swift.Int", "0"), Arg("tail", "Swift.String", "compute()"));
        var favored = Method("f", disfavored: false, Arg("", "Swift.Int"), Arg("c", "Swift.Int", "0"));
        var child = Host(target, twin);
        child.ResolvedSuperclass = Host(favored);

        var plan = SwiftOverloadCallPinning.Plan(target, arg => arg.HasDefaultArg, typeDatabase: null);

        Assert.False(plan.IsAmbiguous);
        Assert.Equal("a: 0", plan.PinFor(a));
    }

    [Fact]
    public void TwoFavoredSiblingsTiedAboveADisfavoredTarget_ReducedCallIsAmbiguous_Refused()
    {
        // A disfavored f(_:a: Bool = false, tail:) beside favored f(_:b: Int32 = seed()) and
        // f(_:b: String = name()): both favored overloads outrank the target and tie with each other,
        // so Swift rejects `f(subject)`. A pinned `a: false` would compile but stand for a call Swift
        // itself refuses.
        var target = Method("f", disfavored: true,
            Arg("", "Swift.String"), Arg("a", "Swift.Bool", "false"), Arg("tail", "Swift.String", "compute()"));
        var intB = Method("f", disfavored: false, Arg("", "Swift.String"), Arg("b", "Swift.Int32", "seed()"));
        var stringB = Method("f", disfavored: false, Arg("", "Swift.String"), Arg("b", "Swift.String", "name()"));
        Host(target, intB, stringB);

        var plan = SwiftOverloadCallPinning.Plan(target, arg => arg.HasDefaultArg, typeDatabase: null);

        Assert.True(plan.IsAmbiguous);
    }

    [Fact]
    public void InOutSiblingTakesNoByValueCall_TwinsStayAmbiguous()
    {
        // Disfavored twins f(_:a: Int = 0, tail:) and f(_:b: Int = 0, tail:) beside a favored
        // f(_: inout String, c:). The wrapper passes `subject` by value, which the inout overload
        // cannot take, so it settles nothing and `f(subject)` stays ambiguous.
        var target = Method("f", disfavored: true,
            Arg("", "Swift.String"), Arg("a", "Swift.Int", "0"), Arg("tail", "Swift.String", "compute()"));
        var twin = Method("f", disfavored: true,
            Arg("", "Swift.String"), Arg("b", "Swift.Int", "0"), Arg("tail", "Swift.String", "compute()"));
        var inout = Method("f", disfavored: false,
            Arg("", "Swift.String") with { IsInOut = true }, Arg("c", "Swift.Int32", "seed()"));
        Host(target, twin, inout);

        var plan = SwiftOverloadCallPinning.Plan(target, arg => arg.HasDefaultArg, typeDatabase: null);

        Assert.True(plan.IsAmbiguous);
        Assert.Equal(SwiftOverloadCallPinning.Describe(twin), plan.WinningSibling);
    }

    [Fact]
    public void FavoredSiblingTakingTheCallThroughAConversion_SettlesIt_IsNotAmbiguous()
    {
        // Disfavored twins f(_: String, a: Int = 0, tail:) and f(_: String, b: Int = 0, tail:)
        // beside a favored f(_: Any, c: Int = 0): Swift weighs favoring before the existential
        // conversion and takes the `Any` overload for `f(subject)`, so the target's trim pins `a: 0`.
        var a = Arg("a", "Swift.Int", "0");
        var target = Method("f", disfavored: true, Arg("", "Swift.String"), a, Arg("tail", "Swift.String", "compute()"));
        var twin = Method("f", disfavored: true,
            Arg("", "Swift.String"), Arg("b", "Swift.Int", "0"), Arg("tail", "Swift.String", "compute()"));
        var any = Method("f", disfavored: false, Arg("", "Swift.Any"), Arg("c", "Swift.Int", "0"));
        Host(target, twin, any);

        var plan = SwiftOverloadCallPinning.Plan(target, arg => arg.HasDefaultArg, typeDatabase: null);

        Assert.False(plan.IsAmbiguous);
        Assert.Equal("a: 0", plan.PinFor(a));
    }

    [Fact]
    public void InheritedSibling_Competes()
    {
        // Derived declares a disfavored run(x:flag: = false); Base declares run(x:). The inherited
        // run(x:) takes the reduced run(x:) call, so `flag` is spelled out.
        var flag = Arg("flag", "Swift.Bool", "false");
        var target = Method("run", disfavored: true, Arg("x", "Swift.Int"), flag);
        var inherited = Method("run", disfavored: false, Arg("x", "Swift.Int"));
        var derived = Host(target);
        derived.ResolvedSuperclass = Host(inherited);

        var plan = SwiftOverloadCallPinning.Plan(target, arg => arg.HasDefaultArg, typeDatabase: null);

        Assert.False(plan.IsRefused);
        Assert.Equal("flag: false", plan.PinFor(flag));
    }

    [Fact]
    public void AncestorOverloadOnResultTypeOnly_IsNotTakenForAnOverride()
    {
        // Base declares f(x:) -> String; Derived declares f(x:) -> Int (disfavored) and the target
        // f(x:flag: = false) -> String. Derived's f(x:) overloads Base's on the result type rather
        // than overriding it, so Base's f(x:) still takes the reduced f(x:) call with no defaults.
        var flag = Arg("flag", "Swift.Bool", "false");
        var target = Method("f", disfavored: false, Arg("x", "Swift.Int"), flag) with { CSSignature = WithResult("Swift.String", Arg("x", "Swift.Int"), flag) };
        var intResult = Method("f", disfavored: true) with { CSSignature = WithResult("Swift.Int", Arg("x", "Swift.Int")) };
        var stringResult = Method("f", disfavored: false) with { CSSignature = WithResult("Swift.String", Arg("x", "Swift.Int")) };
        var derived = Host(target, intResult);
        derived.ResolvedSuperclass = Host(stringResult);

        var plan = SwiftOverloadCallPinning.Plan(target, arg => arg.HasDefaultArg, typeDatabase: null);

        Assert.Equal("flag: false", plan.PinFor(flag));
    }

    [Fact]
    public void AncestorOverloadOnGenericConstraintsOnly_IsNotTakenForAnOverride()
    {
        // Base declares f<T: P>(x:); Child declares the target f<T: P>(x:flag: = false) and a
        // disfavored f<T: Q>(x:). Child's f(x:) overloads Base's on its constraint, so Base's f(x:)
        // still takes the reduced f(x:) call.
        var flag = Arg("flag", "Swift.Bool", "false");
        var target = Method("f", disfavored: false, Arg("x", "τ_0_0", generic: true), flag) with { RawGenericSig = "<τ_0_0 where τ_0_0 : TestLib.P>" };
        var constrainedToQ = Method("f", disfavored: true, Arg("x", "τ_0_0", generic: true)) with { RawGenericSig = "<τ_0_0 where τ_0_0 : TestLib.Q>" };
        var inherited = Method("f", disfavored: false, Arg("x", "τ_0_0", generic: true)) with { RawGenericSig = "<τ_0_0 where τ_0_0 : TestLib.P>" };
        var child = Host(target, constrainedToQ);
        child.ResolvedSuperclass = Host(inherited);

        var plan = SwiftOverloadCallPinning.Plan(target, arg => arg.HasDefaultArg, typeDatabase: null);

        Assert.Equal("flag: false", plan.PinFor(flag));
    }

    [Fact]
    public void AncestorMemberTheTargetOverrides_IsNotARival()
    {
        var target = Method("f", disfavored: false, Arg("x", "Swift.Int"), Arg("flag", "Swift.Bool", "false")) with { IsOverride = true };
        var overridden = Method("f", disfavored: false, Arg("x", "Swift.Int"), Arg("flag", "Swift.Bool", "false"));
        var child = Host(target);
        child.ResolvedSuperclass = Host(overridden);

        var plan = SwiftOverloadCallPinning.Plan(target, arg => arg.HasDefaultArg, typeDatabase: null);

        Assert.Same(SwiftCallPinPlan.Unchanged, plan);
    }

    [Fact]
    public void AncestorInitializerTheTargetOverrides_IsNotARival()
    {
        // Base declares required init(value:label: = computed()); Derived repeats it as an
        // override. An initializer's result is its own class, so the two differ only in that, and
        // Derived(value:) reaches Derived's own initializer.
        var label = Arg("label", "Swift.String", hasDefault: true);
        var target = Method("init", disfavored: false, Arg("value", "Swift.Int"), label) with
        {
            IsConstructor = true,
            IsOverride = true,
            CSSignature = WithResult("TestLib.Derived", Arg("value", "Swift.Int"), label),
        };
        var overridden = Method("init", disfavored: false) with
        {
            IsConstructor = true,
            CSSignature = WithResult("TestLib.Base", Arg("value", "Swift.Int"), Arg("label", "Swift.String", hasDefault: true)),
        };
        var derived = Host(target);
        derived.ResolvedSuperclass = Host(overridden);

        var plan = SwiftOverloadCallPinning.Plan(target, arg => arg.HasDefaultArg, typeDatabase: null);

        Assert.Same(SwiftCallPinPlan.Unchanged, plan);
    }

    [Fact]
    public void AncestorInitializerWithAnotherParameterList_StillCompetes()
    {
        // Derived's override init(value:label: = computed()) does not hide Base's init(value:), which
        // takes the reduced Derived(value:) call.
        var label = Arg("label", "Swift.String", hasDefault: true);
        var target = Method("init", disfavored: false, Arg("value", "Swift.Int"), label) with
        {
            IsConstructor = true,
            IsOverride = true,
            CSSignature = WithResult("TestLib.Derived", Arg("value", "Swift.Int"), label),
        };
        var inherited = Method("init", disfavored: false) with
        {
            IsConstructor = true,
            CSSignature = WithResult("TestLib.Base", Arg("value", "Swift.Int")),
        };
        var derived = Host(target);
        derived.ResolvedSuperclass = Host(inherited);

        var plan = SwiftOverloadCallPinning.Plan(target, arg => arg.HasDefaultArg, typeDatabase: null);

        Assert.True(plan.IsRefused);
    }

    [Theory]
    [InlineData("TestLib.B", false)]
    [InlineData("TestLib.A", true)]
    [InlineData("OtherLib.A", true)]
    public void SiblingPinningTheTypeParameter_CompetesOnlyForThatSpecialization(string specializedFor, bool refused)
    {
        // A copy specialized for B calls Box<B>(to:), which the `V == A` extension's initializer
        // cannot take; the copy for A (however the pin spells A's module) meets it.
        var target = PinnedBoxTarget();
        var specialized = target with
        {
            MangledName = "SBW_CSM_init_" + specializedFor,
            SpecializedFrom = target,
            GenericParameters = new List<GenericArgumentDecl>(),
            CSSignature = new List<ArgumentDecl>
            {
                target.CSSignature[0] with { SwiftTypeSpec = new NamedTypeSpec("TestLib.Box", new NamedTypeSpec(specializedFor)) },
                target.CSSignature[1] with { SwiftTypeSpec = new NamedTypeSpec(specializedFor), IsGeneric = false },
                target.CSSignature[2],
            },
        };

        var plan = SwiftOverloadCallPinning.Plan(specialized, arg => arg.HasDefaultArg, typeDatabase: null);

        Assert.Equal(refused, plan.IsRefused);
    }

    [Theory]
    [InlineData("TestLib.B", false)]
    [InlineData("TestLib.A", true)]
    [InlineData(null, true)]
    public void SiblingPinningTheTypeParameter_CompetesOnlyForTheConformerPassed(string? passed, bool refused)
    {
        // The concrete-specialization wrapper plans the generic declaration's own call and says what
        // it passes for the type parameter, which binds it the same way.
        var target = PinnedBoxTarget();

        var plan = SwiftOverloadCallPinning.Plan(target, arg => arg.HasDefaultArg, typeDatabase: null,
            concreteArgType: arg => arg.Name == "to" ? passed : null);

        Assert.Equal(refused, plan.IsRefused);
    }

    /// <summary>
    /// <c>struct Box&lt;V: P&gt; { init(to: V, timing: Int = computed()) }</c> beside
    /// <c>extension Box where V == A { init(to: V, mode: Int = computed(), timing: Int = computed()) }</c>;
    /// returns the first initializer.
    /// </summary>
    private static MethodDecl PinnedBoxTarget()
    {
        var typeParameter = new GenericArgumentDecl("τ_0_0", "V",
            new List<GenericParameterConformance> { new(["τ_0_0"], SwiftTypeName.FromModuleQualifiedName("TestLib.P"), ConformanceKind.Protocol) },
            new List<GenericParameterConformance>());
        var pinnedToA = typeParameter with
        {
            GenericConformances = new List<GenericParameterConformance> { new(["τ_0_0"], SwiftTypeName.FromModuleQualifiedName("TestLib.A"), ConformanceKind.ConcreteType) },
        };
        var timing = Arg("timing", "Swift.Int", hasDefault: true);
        var target = Method("init", disfavored: false, Arg("to", "τ_0_0", generic: true), timing) with
        {
            IsConstructor = true,
            GenericParameters = new List<GenericArgumentDecl> { typeParameter },
            CSSignature = WithResult("TestLib.Box<τ_0_0>", Arg("to", "τ_0_0", generic: true), timing),
        };
        var extensionInit = Method("init", disfavored: false) with
        {
            IsConstructor = true,
            GenericParameters = new List<GenericArgumentDecl> { pinnedToA },
            CSSignature = WithResult("TestLib.Box<τ_0_0>", Arg("to", "τ_0_0", generic: true),
                Arg("mode", "Swift.Int", hasDefault: true), Arg("timing", "Swift.Int", hasDefault: true)),
        };
        var box = Host(target, extensionInit);
        box.GenericParameters = new List<GenericArgumentDecl> { typeParameter };
        return target;
    }

    [Fact]
    public void StrippedDebugParameters_SharingALabelWithAPassedArgument_StillCountAsDefaults()
    {
        // f(file a: Int, b: Int = computed(), file: StaticString = #file, file: StaticString = #file)
        // has had both debug parameters removed; its reduced f(file:) call needs three defaults,
        // so the sibling f(file:c:d:) needing two wins it.
        var passed = Arg("file", "Swift.Int");
        var computed = Arg("b", "Swift.Int", "computed()");
        var target = Method("f", disfavored: false, passed, computed,
            Arg("file", "Swift.StaticString", "#file"), Arg("file", "Swift.StaticString", "#file"));
        target.SignatureBeforeDebugStrip = target.CSSignature;
        target.CSSignature = target.CSSignature.Take(3).ToList();
        var sibling = Method("f", disfavored: false, Arg("file", "Swift.Int"), Arg("c", "Swift.Int", "computed()"), Arg("d", "Swift.Int", "computed()"));
        Host(target, sibling);

        var plan = SwiftOverloadCallPinning.Plan(target, arg => arg.HasDefaultArg, typeDatabase: null);

        Assert.True(plan.IsRefused);
    }

    [Fact]
    public void GateReduction_LeavesAnInteriorDebugParameterToSwift()
    {
        // f(value:file: = #file, edges: = computed(), line: = #line) reduced by one default: the
        // @_cdecl wrapper calls f(value:) and lets Swift fill `file` too, so the sibling
        // f(value:count:other:), needing two defaults to the target's three, wins the call.
        var file = Arg("file", "Swift.StaticString", "#file");
        var target = Method("f", disfavored: false, Arg("value", "Swift.Int"), file,
            Arg("edges", "Swift.Int", "computed()"), Arg("line", "Swift.UInt", "#line"));
        var sibling = Method("f", disfavored: false, Arg("value", "Swift.Int"),
            Arg("count", "Swift.Int", "computed()"), Arg("other", "Swift.Int", "computed()"));
        Host(target, sibling);

        var args = target.CSSignature.Skip(1).ToList();
        var omitted = new HashSet<ArgumentDecl>(
            DefaultParameterOverloadEmitter.GateReductionOmittedIndices(args, 1).Select(i => args[i]),
            ReferenceEqualityComparer.Instance);
        Assert.Contains(file, omitted);

        var plan = SwiftOverloadCallPinning.Plan(target, omitted.Contains, typeDatabase: null);

        Assert.True(plan.IsRefused || plan.PinCount > 0);
    }

    [Fact]
    public void GateReducedOverload_IsReplayedAgainstTheDeclarationItWasReducedFrom()
    {
        // f(value:x: = computed(), edges: = computed(), line: = #line) reduced by one default is
        // f(value:x:), which the sibling f(value:count:other:) cannot take. Trimming `x` from the
        // reduced form calls f(value:): Swift weighs the full declaration's three omitted defaults
        // against the sibling's two, so the sibling wins it.
        var target = Method("f", disfavored: false, Arg("value", "Swift.Int"), Arg("x", "Swift.Int", "computed()"),
            Arg("edges", "Swift.Int", "computed()"), Arg("line", "Swift.UInt", "#line"));
        var sibling = Method("f", disfavored: false, Arg("value", "Swift.Int"),
            Arg("count", "Swift.Int", "computed()"), Arg("other", "Swift.Int", "computed()"));
        Host(target, sibling);
        var reduced = DefaultParameterOverloadEmitter.BuildGateReducedDecl(target, 1);
        var x = reduced.CSSignature.Single(a => a.Name == "x");

        Assert.False(SwiftOverloadCallPinning.Plan(reduced, _ => false, typeDatabase: null).IsRefused);
        Assert.True(SwiftOverloadCallPinning.Plan(reduced, arg => ReferenceEquals(arg, x), typeDatabase: null).IsRefused);
    }

    [Fact]
    public void GateReducedOverload_WithCopiedArgumentsAfterTheDebugStrip_PairsThemByPosition()
    {
        // init(value:file:x:y:edges:line:) reduced by one default and debug-stripped is
        // (value, x, y); a replayed render holds copies of those arguments beside the stripped
        // list. Trimming `y` calls init(value:x:), which the sibling init(value:x:other:misc:),
        // needing two defaults to the full declaration's four, wins.
        var target = Method("init", disfavored: false, Arg("value", "Swift.Int"), Arg("file", "Swift.StaticString", "#file"),
            Arg("x", "Swift.Int", "computed()"), Arg("y", "Swift.Int", "computed()"),
            Arg("edges", "Swift.Int", "computed()"), Arg("line", "Swift.UInt", "#line"));
        var sibling = Method("init", disfavored: false, Arg("value", "Swift.Int"), Arg("x", "Swift.Int"),
            Arg("other", "Swift.Int", "computed()"), Arg("misc", "Swift.Int", "computed()"));
        Host(target, sibling);
        var reduced = DefaultParameterOverloadEmitter.BuildGateReducedDecl(target, 1);
        reduced.SignatureBeforeDebugStrip = reduced.CSSignature;
        reduced.CSSignature = reduced.CSSignature
            .Where((a, i) => i == 0 || !DefaultParameterOverloadEmitter.IsDebugParameter(a))
            .Select(a => a with { })
            .ToList();
        var y = reduced.CSSignature.Single(a => a.Name == "y");

        Assert.True(SwiftOverloadCallPinning.Plan(reduced, arg => ReferenceEquals(arg, y), typeDatabase: null).IsRefused);
    }

    [Fact]
    public void GateReducedOverload_SpellsOutOnlyAParameterItStillCarries()
    {
        // f(value:x: = 1, edges: = 2) beside f(value:count: = computed()): reduced to f(value:x:)
        // and trimmed to f(value:), the call needs `x: 1` written out, which the reduced form can
        // still do; `edges` is gone from it and is never pinned.
        var x = Arg("x", "Swift.Int", "1");
        var target = Method("f", disfavored: false, Arg("value", "Swift.Int"), x, Arg("edges", "Swift.Int", "2"));
        var sibling = Method("f", disfavored: false, Arg("value", "Swift.Int"), Arg("count", "Swift.Int", "computed()"));
        Host(target, sibling);
        var reduced = DefaultParameterOverloadEmitter.BuildGateReducedDecl(target, 1);
        var reducedX = reduced.CSSignature.Single(a => a.Name == "x");

        var plan = SwiftOverloadCallPinning.Plan(reduced, arg => ReferenceEquals(arg, reducedX), typeDatabase: null);

        Assert.False(plan.IsRefused);
        Assert.Equal(1, plan.PinCount);
        Assert.Equal("x: 1", plan.PinFor(reducedX));
    }

    [Fact]
    public void VariadicSibling_TakesTheCallWithoutVariadicArguments()
    {
        // make(using:flag: = false) beside make(using:_: Int...): a variadic parameter may take no
        // arguments, so the sibling takes the reduced make(using:) call.
        var flag = Arg("flag", "Swift.Bool", "false");
        var target = Method("make", disfavored: false, Arg("using", "τ_0_0", generic: true), flag);
        var variadic = Arg("", "Swift.Int");
        variadic.SwiftTypeSpec = new NamedTypeSpec("Swift.Array", new NamedTypeSpec("Swift.Int") { IsVariadic = true });
        var sibling = Method("make", disfavored: false, Arg("using", "TestLib.Item"), variadic);
        Host(target, sibling);

        var plan = SwiftOverloadCallPinning.Plan(target, arg => !arg.IsGeneric, typeDatabase: null);

        Assert.Equal("flag: false", plan.PinFor(flag));
    }

    [Fact]
    public void SiblingWhoseDebugParametersEmissionRemoved_IsReplayedAsSwiftDeclaresIt()
    {
        // Favored f(x:file:line:) has already had its debug parameters removed for its own shim;
        // Swift still sees them. The disfavored target f(x:file:) spelling out `file:` therefore does
        // not rule the sibling out, and with nothing else to spell the call is refused.
        var target = Method("f", disfavored: true, Arg("x", "Swift.Int"), Arg("file", "Swift.StaticString", "#file"));
        var sibling = Method("f", disfavored: false,
            Arg("x", "Swift.Int"), Arg("file", "Swift.StaticString", "#file"), Arg("line", "Swift.UInt", "#line"));
        sibling.SignatureBeforeDebugStrip = sibling.CSSignature;
        sibling.CSSignature = sibling.CSSignature.Take(2).ToList();
        Host(target, sibling);

        var plan = SwiftOverloadCallPinning.Plan(target, DefaultParameterOverloadEmitter.IsDebugParameter, typeDatabase: null);

        Assert.True(plan.IsRefused);
    }

    [Fact]
    public void ValueOfAKnownType_IsNoFunction()
    {
        // equal(_: String, line: Int = compute()) beside equal<T>(_: (Int) -> T, line: Int =
        // compute()): a String is never a closure, so the sibling cannot take equal("x").
        var line = Arg("line", "Swift.Int", "compute()");
        var target = Method("equal", disfavored: false, Arg("", "Swift.String"), line);
        var sibling = Method("equal", disfavored: false, ArgOfSpec("", "(Swift.Int) -> τ_0_0"), Arg("line", "Swift.Int", "compute()"));
        Host(target, sibling);

        var plan = SwiftOverloadCallPinning.Plan(target, arg => arg.HasDefaultArg, typeDatabase: null);

        Assert.Same(SwiftCallPinPlan.Unchanged, plan);
    }

    [Theory]
    [InlineData("(Foundation.HTTPURLResponse, (Swift.Int) -> ()) -> ()", false)]
    [InlineData("(Foundation.HTTPURLResponse) -> ()", true)]
    public void ClosureSibling_TakesOnlyAClosureOfItsArity(string siblingHandler, bool refused)
    {
        // on(queue:perform:) overloaded on its handler's arity: the target's closure can only
        // reach a sibling handler taking as many parameters.
        var target = Method("on", disfavored: false,
            Arg("queue", "Foundation.DispatchQueue", "compute()"), ArgOfSpec("perform", "(Foundation.HTTPURLResponse) -> ()"));
        var sibling = Method("on", disfavored: false,
            Arg("queue", "Foundation.DispatchQueue", "compute()"), ArgOfSpec("perform", siblingHandler));
        Host(target, sibling);

        var plan = SwiftOverloadCallPinning.Plan(target, arg => arg.HasDefaultArg, typeDatabase: null);

        Assert.Equal(refused, plan.IsRefused);
    }

    [Theory]
    [InlineData("Foundation.URL", false)]
    [InlineData("Foundation.InputStream", false)]
    [InlineData("Foundation.UnknownBox", true)]
    public void StructValue_ReachesNoOtherKnownStructOrClass(string siblingType, bool refused)
    {
        // upload(_: Data, with: Int, interceptor: = compute()) beside upload(_: <sibling>, with:
        // Int, interceptor: = compute()): a struct converts into no other struct and no class; a
        // type the database does not know may be an alias of Data.
        var types = new TypeDatabase();
        var foundation = new ModuleTypeDatabase("Foundation", "/tmp/Foundation.dylib");
        foreach (var (name, kind) in new[] { ("Data", TypeRecordKind.Struct), ("URL", TypeRecordKind.Struct), ("InputStream", TypeRecordKind.Class) })
        {
            var swiftName = SwiftTypeName.FromModuleQualifiedName($"Foundation.{name}");
            foundation.RegisterType(swiftName, new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("Foundation", name),
                SwiftTypeName = swiftName,
                MetadataAccessor = string.Empty,
                Flags = TypeRecordFlags.None,
                Kind = kind,
            });
        }
        types.AddModuleDatabase(foundation);
        var target = Method("upload", disfavored: false,
            Arg("", "Foundation.Data"), Arg("with", "Swift.Int"), Arg("interceptor", "Swift.Int", "compute()"));
        var sibling = Method("upload", disfavored: false,
            Arg("", siblingType), Arg("with", "Swift.Int"), Arg("interceptor", "Swift.Int", "compute()"));
        Host(target, sibling);

        var plan = SwiftOverloadCallPinning.Plan(target, arg => arg.HasDefaultArg, types);

        Assert.Equal(refused, plan.IsRefused);
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    public void AsyncTarget_OutranksASynchronousSiblingUnlessDisfavoredAgainstIt(
        bool targetDisfavored, bool siblingDisfavored, bool refused)
    {
        // store(_:forKey:toDisk: = compute()) async beside a synchronous store(_:forKey:): the call
        // is awaited, so it is in an async context, where Swift ranks the synchronous declaration
        // below the async one even though it needs fewer defaults; only favoring weighs more.
        var target = Method("store", targetDisfavored,
            Arg("", "Swift.Int"), Arg("forKey", "Swift.String"), Arg("toDisk", "Swift.Bool", "compute()")) with { IsAsync = true };
        var sibling = Method("store", siblingDisfavored, Arg("", "Swift.Int"), Arg("forKey", "Swift.String"));
        Host(target, sibling);

        var plan = SwiftOverloadCallPinning.Plan(target, arg => arg.HasDefaultArg, typeDatabase: null);

        Assert.Equal(refused, plan.IsRefused);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void SynchronousTarget_OutranksAsyncSibling(bool targetDisfavored, bool siblingIsVariadic)
    {
        // A synchronous wrapper cannot call the async sibling, even when that sibling
        // would accept the call without its variadic argument or the target is disfavored.
        var target = Method("log", targetDisfavored,
            Arg("", "Swift.Int"), Arg("line", "Swift.UInt", "#line"));
        var leading = Arg("", "Swift.Int");
        var variadic = Arg("values", "Swift.Int");
        variadic.SwiftTypeSpec = new NamedTypeSpec("Swift.Array", new NamedTypeSpec("Swift.Int") { IsVariadic = true });
        var sibling = (siblingIsVariadic
            ? Method("log", disfavored: false, leading, variadic)
            : Method("log", disfavored: false, leading)) with { IsAsync = true };
        Host(target, sibling);

        var plan = SwiftOverloadCallPinning.Plan(target, arg => arg.HasDefaultArg, typeDatabase: null);

        Assert.Same(SwiftCallPinPlan.Unchanged, plan);
    }

    // A synchronous member isolated to an actor binds as async: its wrapper awaits it from an async
    // body, where Swift takes a declared-async overload that accepts the call over the synchronous
    // declaration, favoring included. The wrapper calls such a member by its full name, which only
    // declarations with exactly its labels share; where it cannot, the member is refused.

    private static MethodDecl Lifted(MethodDecl method) => method with { IsAsync = true, IsAsyncByIsolation = true };

    private static MethodDecl DeclaredAsync(MethodDecl method) => method with { IsAsync = true };

    [Fact]
    public void LiftedTarget_AsyncSiblingTakingTheCallThroughADefault_IsCalledByItsFullName()
    {
        // bump(_:) isolated beside bump(_:extra: = 100) async: `await box.bump(x)` runs the async
        // sibling; `await box.bump(_:)(x)` names only bump(_:).
        var target = Lifted(Method("bump", disfavored: false, Arg("", "Swift.Int32")));
        var sibling = DeclaredAsync(Method("bump", disfavored: false, Arg("", "Swift.Int32"), Arg("extra", "Swift.Int32", "100")));
        Host(target, sibling);

        Assert.True(SwiftOverloadCallPinning.CallsByFullName(target));
        Assert.Null(SwiftOverloadCallPinning.LiftedCallWinner(target, typeDatabase: null));
        Assert.Equal("__self.bump(_:)(value)",
            SwiftOverloadCallPinning.SpellAwaitedCall(target, "__self.bump", [("", "value")]));
        // The declared-async sibling itself is awaited as Swift ranks it, by its base name.
        Assert.False(SwiftOverloadCallPinning.CallsByFullName(sibling));
        Assert.Equal("__self.bump(value, extra: e)",
            SwiftOverloadCallPinning.SpellAwaitedCall(sibling, "__self.bump", [("", "value"), ("extra: ", "e")]));
    }

    [Fact]
    public void LiftedTarget_FullName_MovesEveryLabelIntoTheCallee()
    {
        var target = Lifted(Method("move", disfavored: false,
            Arg("", "Swift.Int32"), Arg("to", "Swift.Int32"), Arg("in", "Swift.Int32")));
        Host(target);

        Assert.Equal("value.move(_:to:`in`:)(_a0, _a1, _a2)",
            SwiftOverloadCallPinning.SpellAwaitedCall(target, "value.move", [("", "_a0"), ("to: ", "_a1"), ("in: ", "_a2")]));
    }

    [Fact]
    public void LiftedTarget_WithNoParameters_IsRefusedWhenAnAsyncSiblingTakesTheCall()
    {
        // A full name needs a label, so `await box.reset()` stays by base name, and a
        // reset(extra: = 100) async beside it takes that call.
        var target = Lifted(Method("reset", disfavored: false));
        var sibling = DeclaredAsync(Method("reset", disfavored: false, Arg("extra", "Swift.Int32", "100")));
        Host(target, sibling);

        Assert.False(SwiftOverloadCallPinning.CallsByFullName(target));
        Assert.Equal("reset(extra:) async", SwiftOverloadCallPinning.LiftedCallWinner(target, typeDatabase: null));
    }

    [Fact]
    public void LiftedTarget_AsyncTwinUnderTheSameFullName_IsRefused()
    {
        var target = Lifted(Method("twin", disfavored: false, Arg("", "Swift.Int32")));
        var twin = DeclaredAsync(Method("twin", disfavored: false, Arg("", "Swift.Int32")));
        Host(target, twin);

        Assert.Equal("twin(_:) async", SwiftOverloadCallPinning.LiftedCallWinner(target, typeDatabase: null));
        // The twin, declared async, is what the awaited call reaches: it is not refused.
        Assert.Null(SwiftOverloadCallPinning.LiftedCallWinner(twin, typeDatabase: null));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void LiftedTarget_NoDeclaredAsyncRival_IsNotRefused(bool siblingLifted, bool otherLabels)
    {
        // A synchronous sibling (isolated or not) loses to nothing here, and an async sibling whose
        // labels the call cannot match does not take it.
        var target = Lifted(Method("reset", disfavored: false));
        var sibling = otherLabels
            ? DeclaredAsync(Method("reset", disfavored: false, Arg("hard", "Swift.Bool")))
            : Method("reset", disfavored: false, Arg("extra", "Swift.Int32", "100"));
        if (siblingLifted)
            sibling = Lifted(sibling);
        Host(target, sibling);

        Assert.Null(SwiftOverloadCallPinning.LiftedCallWinner(target, typeDatabase: null));
    }

    [Fact]
    public void LiftedTarget_AsyncSiblingWhoseDebugParametersEmissionRemoved_KeepsItsSwiftFullName()
    {
        // f(_:) isolated beside f(_:line: = #line) async, whose own shim already dropped `line`:
        // Swift still names the sibling f(_:line:), so `await f(_:)(x)` names only the target,
        // whichever of the two emission reached first.
        var target = Lifted(Method("f", disfavored: false, Arg("", "Swift.Int32")));
        var sibling = DeclaredAsync(Method("f", disfavored: false,
            Arg("", "Swift.Int32"), Arg("line", "Swift.UInt", "#line")));
        sibling.SignatureBeforeDebugStrip = sibling.CSSignature;
        sibling.CSSignature = sibling.CSSignature.Take(2).ToList();
        Host(target, sibling);

        Assert.Null(SwiftOverloadCallPinning.LiftedCallWinner(target, typeDatabase: null));
    }

    [Theory]
    [InlineData("extra", false)]
    [InlineData("", true)]
    public void LiftedTarget_VariadicAsyncSibling_TakesTheFullNameCallOnlyUnderTheSameLabels(string variadicLabel, bool refused)
    {
        // f(_:) isolated beside f(_:extra: Int32...) async: `await f(_:)(x)` names only f(_:). A
        // variadic sibling under the member's own labels, f(_: Int32...) async, is named by it too
        // and takes the single argument.
        var target = Lifted(Method("f", disfavored: false, Arg("", "Swift.Int32")));
        var variadic = Arg(variadicLabel, "Swift.Int32");
        variadic.SwiftTypeSpec = new NamedTypeSpec("Swift.Array", new NamedTypeSpec("Swift.Int32") { IsVariadic = true });
        var sibling = DeclaredAsync(variadicLabel.Length == 0
            ? Method("f", disfavored: false, variadic)
            : Method("f", disfavored: false, Arg("", "Swift.Int32"), variadic));
        Host(target, sibling);

        Assert.Equal(refused, SwiftOverloadCallPinning.LiftedCallWinner(target, typeDatabase: null) != null);
    }

    [Fact]
    public void LiftedTarget_TrimmedCall_DisfavoredAsyncSiblingStillTakesIt()
    {
        // A trimmed variant of an isolated member leaves `flag` to Swift, so its call stays by base
        // name: bump(_:) async, though disfavored, takes it from the synchronous declaration in the
        // async body, and the variant is refused. Favoring would decide it between two async ones.
        var target = Lifted(Method("bump", disfavored: false, Arg("", "Swift.Int32"), Arg("flag", "Swift.Bool", "compute()")));
        var sibling = DeclaredAsync(Method("bump", disfavored: true, Arg("", "Swift.Int32")));
        Host(target, sibling);

        Assert.True(SwiftOverloadCallPinning.Plan(target, arg => arg.HasDefaultArg, typeDatabase: null).IsRefused);

        var declared = DeclaredAsync(Method("bump", disfavored: false, Arg("", "Swift.Int32"), Arg("flag", "Swift.Bool", "compute()")));
        Host(declared, sibling);
        Assert.False(SwiftOverloadCallPinning.Plan(declared, arg => arg.HasDefaultArg, typeDatabase: null).IsRefused);
    }

    [Fact]
    public void LiftedTarget_VariadicOrReducedCall_KeepsTheBaseName()
    {
        var variadic = Arg("", "Swift.Int32");
        variadic.SwiftTypeSpec = new NamedTypeSpec("Swift.Array", new NamedTypeSpec("Swift.Int32") { IsVariadic = true });
        var target = Lifted(Method("sum", disfavored: false, variadic));
        Host(target);
        Assert.False(SwiftOverloadCallPinning.CallsByFullName(target));

        var full = Lifted(Method("bump", disfavored: false, Arg("", "Swift.Int32"), Arg("extra", "Swift.Int32", "1")));
        var reduced = Lifted(Method("bump", disfavored: false, Arg("", "Swift.Int32"))) with { DefaultArgumentsOmittedFrom = full };
        Host(full);
        Assert.False(SwiftOverloadCallPinning.CallsByFullName(reduced));
    }

    // ── Siblings another declaration adds ────────────────────────────────
    //
    // The awaited call sees the members every module the wrapper imports declares on the receiver,
    // and a conformed protocol's extension members, not only those the type's own declaration lists.

    [Fact]
    public void LiftedExtensionMember_AsyncSiblingADependencyDeclaresOnTheReceiver_TakesTheBaseNameCall()
    {
        // TestLib extends Dep.Target with an isolated ping(); Dep declares ping(extra: = 100) async on
        // Target itself. `await target.ping()` runs Dep's member.
        var (target, dependency) = CrossModuleReceiver(
            DeclaredAsync(Method("ping", disfavored: false, Arg("extra", "Swift.Int32", "100"))));
        var ping = Lifted(Method("ping", disfavored: false));
        AddExtensionMember(target, ping);
        var types = new TypeDatabase();
        types.AddDependencyModuleDecl(dependency);

        Assert.Equal("ping(extra:) async", SwiftOverloadCallPinning.LiftedCallWinner(ping, types));
        // Without the dependency's declarations the sibling is not seen, but the call is still refused.
        Assert.True(SwiftOverloadCallPinning.IsUnseenRival(SwiftOverloadCallPinning.LiftedCallWinner(ping, typeDatabase: null)!));
    }

    [Fact]
    public void LiftedExtensionMember_DependencyNotParsed_BaseNameCallIsRefusedAndFullNameCallIsNot()
    {
        // With Dep read from its database alone nothing says Dep declares no async ping(extra:), so a
        // call by base name is withheld; a call by full name reaches only a twin under that full name.
        var (target, _) = CrossModuleReceiver();
        var ping = Lifted(Method("ping", disfavored: false));
        var bump = Lifted(Method("bump", disfavored: false, Arg("", "Swift.Int32")));
        AddExtensionMember(target, ping);
        AddExtensionMember(target, bump);

        var rival = SwiftOverloadCallPinning.LiftedCallWinner(ping, new TypeDatabase());
        Assert.NotNull(rival);
        Assert.True(SwiftOverloadCallPinning.IsUnseenRival(rival!));
        Assert.Contains("module 'Dep'", SwiftOverloadCallPinning.LiftedCallSkipDetail(ping, rival!));
        Assert.Null(SwiftOverloadCallPinning.LiftedCallWinner(bump, new TypeDatabase()));
    }

    [Fact]
    public void LiftedExtensionMember_DependencyAsyncSiblingUnderOtherLabels_DoesNotTakeTheFullNameCall()
    {
        // Dep's bump(_:extra: = 100) async would take `await target.bump(x)`, but the wrapper calls
        // bump(_:)(x), which names only the extension member.
        var (target, dependency) = CrossModuleReceiver(
            DeclaredAsync(Method("bump", disfavored: false, Arg("", "Swift.Int32"), Arg("extra", "Swift.Int32", "100"))));
        var bump = Lifted(Method("bump", disfavored: false, Arg("", "Swift.Int32")));
        AddExtensionMember(target, bump);
        var types = new TypeDatabase();
        types.AddDependencyModuleDecl(dependency);

        Assert.True(SwiftOverloadCallPinning.CallsByFullName(bump));
        Assert.Null(SwiftOverloadCallPinning.LiftedCallWinner(bump, types));
    }

    [Fact]
    public void LiftedRequirementWitness_ProtocolExtensionAsyncSibling_TakesTheBaseNameCall()
    {
        // Counter: P, where P (isolated) declares ping() and its extension ping(extra: = 100) async.
        // From an async body `await counter.ping()` runs the extension member, on the conformer and
        // on the protocol's existential alike.
        var extensionPing = DeclaredAsync(Method("ping", disfavored: false, Arg("extra", "Swift.Int32", "100")));
        extensionPing.IsProtocolExtensionMethod = true;
        var requirement = Lifted(Method("ping", disfavored: false));
        var protocol = TestDecls.Protocol("Pinger", "TestLib", requirement);
        protocol.ExtensionMembers.Add(extensionPing);
        var witness = Lifted(Method("ping", disfavored: false));
        var counter = Host(witness);
        counter.Conformances.Add(new TypeConformance(counter.SwiftTypeName, protocol.SwiftTypeName, ""));
        var module = Module("TestLib", counter, protocol);
        witness.ModuleDecl = module;
        requirement.ModuleDecl = module;
        requirement.ParentDecl = protocol;

        Assert.Equal("ping(extra:) async", SwiftOverloadCallPinning.LiftedCallWinner(witness, typeDatabase: null));
        Assert.Equal("ping(extra:) async", SwiftOverloadCallPinning.LiftedCallWinner(requirement, typeDatabase: null));
    }

    [Fact]
    public void LiftedMember_InheritedProtocolExtensionAsyncSibling_TakesTheBaseNameCall()
    {
        // The extension member sits on a protocol the conformed one refines.
        var extensionPing = DeclaredAsync(Method("ping", disfavored: false, Arg("extra", "Swift.Int32", "100")));
        extensionPing.IsProtocolExtensionMethod = true;
        var root = TestDecls.Protocol("Root", "TestLib");
        root.ExtensionMembers.Add(extensionPing);
        var refined = TestDecls.Protocol("Refined", "TestLib");
        refined.InheritedProtocols.Add(new NamedTypeSpec("Root"));
        var witness = Lifted(Method("ping", disfavored: false));
        var counter = Host(witness);
        counter.Conformances.Add(new TypeConformance(counter.SwiftTypeName, refined.SwiftTypeName, ""));
        witness.ModuleDecl = Module("TestLib", counter, root, refined);

        Assert.Equal("ping(extra:) async", SwiftOverloadCallPinning.LiftedCallWinner(witness, typeDatabase: null));
    }

    [Fact]
    public void LiftedMember_AsyncSiblingOnADependencySuperclass_TakesTheBaseNameCall()
    {
        // Child (TestLib) inherits Dep.Base, which declares ping(extra: = 100) async.
        var (baseClass, dependency) = CrossModuleReceiver(
            DeclaredAsync(Method("ping", disfavored: false, Arg("extra", "Swift.Int32", "100"))));
        var ping = Lifted(Method("ping", disfavored: false));
        var child = Host(ping);
        child.SuperclassNames = [baseClass.SwiftTypeName.ModuleQualifiedName];
        ping.ModuleDecl = Module("TestLib", child);
        var types = new TypeDatabase();
        types.AddDependencyModuleDecl(dependency);

        Assert.Equal("ping(extra:) async", SwiftOverloadCallPinning.LiftedCallWinner(ping, types));
        // An unparsed superclass may declare one too.
        Assert.True(SwiftOverloadCallPinning.IsUnseenRival(SwiftOverloadCallPinning.LiftedCallWinner(ping, new TypeDatabase())!));
    }

    [Fact]
    public void LiftedExtensionMember_AsyncSiblingAThirdModuleDeclaresOnTheReceiver_TakesTheBaseNameCall()
    {
        // TestLib and Dep2 both extend Dep.Target; the wrapper imports both, so Dep2's
        // ping(extra: = 100) async takes `await target.ping()` from TestLib's isolated ping().
        var (target, dependency) = CrossModuleReceiver();
        var ping = Lifted(Method("ping", disfavored: false));
        AddExtensionMember(target, ping);
        var dep2Ping = DeclaredAsync(Method("ping", disfavored: false, Arg("extra", "Swift.Int32", "100")));
        dep2Ping.IsExtensionMethod = true;
        var extended = Host(dep2Ping);
        extended.SwiftTypeName = target.SwiftTypeName;
        extended.Name = "Target";
        dep2Ping.ModuleDecl = Module("Dep2", extended);
        var types = new TypeDatabase();
        types.AddDependencyModuleDecl(dependency);
        types.AddDependencyModuleDecl(dep2Ping.ModuleDecl);

        Assert.Equal("ping(extra:) async", SwiftOverloadCallPinning.LiftedCallWinner(ping, types));
    }

    [Fact]
    public void LiftedWitness_ConformedProtocolOfAnUnparsedModule_BaseNameCallIsRefused()
    {
        // Counter conforms to Other.Pinger, which this generation did not parse: an extension of it
        // may declare an async ping(extra: = 100), so `await counter.ping()` is withheld.
        var witness = Lifted(Method("ping", disfavored: false));
        var counter = Host(witness);
        counter.Conformances.Add(new TypeConformance(counter.SwiftTypeName, SwiftTypeName.FromModuleQualifiedName("Other.Pinger"), ""));
        witness.ModuleDecl = Module("TestLib", counter);

        var rival = SwiftOverloadCallPinning.LiftedCallWinner(witness, new TypeDatabase());
        Assert.NotNull(rival);
        Assert.True(SwiftOverloadCallPinning.IsUnseenRival(rival!));
        Assert.Contains("Other.Pinger", SwiftOverloadCallPinning.LiftedCallSkipDetail(witness, rival!));

        // The standard library's protocols are not looked at.
        var plain = Lifted(Method("ping", disfavored: false));
        var hashable = Host(plain);
        hashable.Conformances.Add(new TypeConformance(hashable.SwiftTypeName, SwiftTypeName.FromModuleQualifiedName("Swift.Hashable"), ""));
        plain.ModuleDecl = Module("TestLib", hashable);
        Assert.Null(SwiftOverloadCallPinning.LiftedCallWinner(plain, new TypeDatabase()));
    }

    [Theory]
    [InlineData("ping(extra:)", true, false, true)]
    [InlineData("ping(extra:)", false, false, false)]
    [InlineData("ping(_:)", true, true, true)]
    [InlineData("ping(extra:)", null, false, true)]
    public void LiftedWitness_UnboundExtensionMemberOnAForeignProtocol_TakesTheCall(
        string printedName, bool? isAsync, bool twin, bool refusedByBaseName)
    {
        // Dep.Pinger is parsed, but TestLib's own `extension Dep.Pinger { func ping(extra: = 100) async }`
        // is a protocol extension the parser keeps only as an unbound member, with no signature.
        var protocol = TestDecls.Protocol("Pinger", "Dep");
        var dependency = Module("Dep", protocol);
        var witness = Lifted(Method("ping", disfavored: false));
        var bump = Lifted(Method("ping", disfavored: false, Arg("", "Swift.Int32")));
        var counter = Host(witness, bump);
        counter.Conformances.Add(new TypeConformance(counter.SwiftTypeName, protocol.SwiftTypeName, ""));
        var module = Module("TestLib", counter);
        module.UnboundForeignReceiverMembers.Add(new UnboundForeignReceiverMember(
            "Dep.Pinger", BindingItemKind.Method, "ping", "Not bound", PrintedName: printedName, IsStatic: false, IsAsync: isAsync));
        witness.ModuleDecl = module;
        bump.ModuleDecl = module;
        var types = new TypeDatabase();
        types.AddDependencyModuleDecl(dependency);

        var rival = SwiftOverloadCallPinning.LiftedCallWinner(witness, types);
        Assert.Equal(refusedByBaseName, rival != null);
        if (rival != null)
            Assert.Contains("TestLib", SwiftOverloadCallPinning.LiftedCallSkipDetail(witness, rival));
        // A call by full name is taken only by a twin under that full name.
        Assert.Equal(twin, SwiftOverloadCallPinning.LiftedCallWinner(bump, types) != null);
    }

    [Fact]
    public void LiftedWitness_UnboundExtensionMember_IsMatchedUnderItsSwiftSpelling()
    {
        // The parser holds `checked` as `_checked` and records the ABI's `checked`; a label that is a
        // keyword is backticked in a call (`inout`) and bare in the ABI's printed name.
        var protocol = TestDecls.Protocol("Pinger", "Dep");
        var dependency = Module("Dep", protocol);
        var keyword = Lifted(Method("_checked", disfavored: false)) with { OriginalSwiftName = "checked" };
        var labelled = Lifted(Method("ping", disfavored: false, Arg("inout", "Swift.Int32")));
        var counter = Host(keyword, labelled);
        counter.Conformances.Add(new TypeConformance(counter.SwiftTypeName, protocol.SwiftTypeName, ""));
        var module = Module("TestLib", counter);
        module.UnboundForeignReceiverMembers.Add(new UnboundForeignReceiverMember(
            "Dep.Pinger", BindingItemKind.Method, "checked", "Not bound", PrintedName: "checked(extra:)", IsStatic: false, IsAsync: true));
        module.UnboundForeignReceiverMembers.Add(new UnboundForeignReceiverMember(
            "Dep.Pinger", BindingItemKind.Method, "ping", "Not bound", PrintedName: "ping(inout:)", IsStatic: false, IsAsync: true));
        keyword.ModuleDecl = module;
        labelled.ModuleDecl = module;
        var types = new TypeDatabase();
        types.AddDependencyModuleDecl(dependency);

        Assert.NotNull(SwiftOverloadCallPinning.LiftedCallWinner(keyword, types));
        Assert.True(SwiftOverloadCallPinning.CallsByFullName(labelled));
        var twin = SwiftOverloadCallPinning.LiftedCallWinner(labelled, types);
        Assert.NotNull(twin);
        Assert.Contains("by its full name", SwiftOverloadCallPinning.LiftedCallSkipDetail(labelled, twin!));
    }

    [Fact]
    public void LiftedTarget_TrimmedCall_ProtocolExtensionAsyncSiblingTakesIt()
    {
        // A trimmed variant of an isolated witness leaves `flag` to Swift and calls bump(x) by base
        // name, which the conformed protocol's extension member bump(_:) async takes from it.
        var extensionBump = DeclaredAsync(Method("bump", disfavored: false, Arg("", "Swift.Int32")));
        extensionBump.IsProtocolExtensionMethod = true;
        var protocol = TestDecls.Protocol("Bumper", "TestLib");
        protocol.ExtensionMembers.Add(extensionBump);
        var target = Lifted(Method("bump", disfavored: false, Arg("", "Swift.Int32"), Arg("flag", "Swift.Bool", "compute()")));
        var counter = Host(target);
        counter.Conformances.Add(new TypeConformance(counter.SwiftTypeName, protocol.SwiftTypeName, ""));
        target.ModuleDecl = Module("TestLib", counter, protocol);

        Assert.True(SwiftOverloadCallPinning.Plan(target, arg => arg.HasDefaultArg, typeDatabase: null).IsRefused);
    }

    /// <summary>
    /// Dep.Target as the parser keeps it for TestLib (no members of its own), and Dep's own module
    /// declaring it with <paramref name="dependencyMembers"/>, for a test to hand the generation or not.
    /// </summary>
    private static (ClassDecl Receiver, ModuleDecl Dependency) CrossModuleReceiver(
        params MethodDecl[] dependencyMembers)
    {
        var receiver = Host();
        receiver.SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Dep.Target");
        receiver.Name = "Target";
        var declared = Host(dependencyMembers);
        declared.SwiftTypeName = receiver.SwiftTypeName;
        declared.Name = "Target";
        var dependency = Module("Dep", declared);
        foreach (var member in dependencyMembers)
            member.ModuleDecl = dependency;
        return (receiver, dependency);
    }

    private static void AddExtensionMember(ClassDecl receiver, MethodDecl member)
    {
        receiver.Methods.Add(member);
        member.ParentDecl = receiver;
        member.IsExtensionMethod = true;
        member.ModuleDecl = Module("TestLib", receiver);
    }

    private static ModuleDecl Module(string name, params TypeDecl[] types)
    {
        var module = new ModuleDecl
        {
            Name = name,
            ParentDecl = null,
            ModuleDecl = null,
            Properties = new List<PropertyDecl>(),
            Methods = new List<MethodDecl>(),
            Types = types.Where(t => t is not ProtocolDecl).ToList(),
            Dependencies = new List<string>(),
            Protocols = types.OfType<ProtocolDecl>().ToList(),
        };
        return module;
    }

    [Fact]
    public void AutoclosureArgument_IsNotTakenByAFunctionParameter()
    {
        // choose(value: @autoclosure () -> Bool, handler:, options: = [1]) beside
        // choose(value: () -> Any, handler:): every wrapper passes `value()`, a Bool, which a
        // function parameter cannot take, so the reduced call stays on the target unpinned.
        var handler = "(Swift.Array<Swift.Int>) -> ()";
        var target = Method("choose", disfavored: false,
            ArgOfSpec("value", "@autoclosure () -> Swift.Bool"), ArgOfSpec("handler", handler),
            Arg("options", "Swift.Array<Swift.Int>", "[1]"));
        var sibling = Method("choose", disfavored: false,
            ArgOfSpec("value", "() -> Swift.Any"), ArgOfSpec("handler", handler));
        Host(target, sibling);

        var plan = SwiftOverloadCallPinning.Plan(target, arg => arg.HasDefaultArg, typeDatabase: null);

        Assert.Same(SwiftCallPinPlan.Unchanged, plan);
    }

    [Fact]
    public void AutoclosureArgument_IsPassedAsItsResult()
    {
        // choose(_: @autoclosure () -> Int, options: = []) beside choose(_: Int): the wrapper passes
        // `value()`, an Int, which the value-taking sibling accepts; spelling `options: []` keeps
        // the call on the target.
        var target = Method("choose", disfavored: false,
            ArgOfSpec("", "@autoclosure () -> Swift.Int"), Arg("options", "Swift.Array<Swift.Int>", "[]"));
        var sibling = Method("choose", disfavored: false, Arg("", "Swift.Int"));
        Host(target, sibling);

        var plan = SwiftOverloadCallPinning.Plan(target, arg => arg.HasDefaultArg, typeDatabase: null);

        Assert.False(plan.IsRefused);
        Assert.Equal("options: []", plan.PinFor(target.CSSignature[2]));
    }

    [Fact]
    public void AutoclosureForwardedAsAValue_InheritedValueOverloadIsARivalEvenWithNothingOmitted()
    {
        // Child.route(_: @autoclosure () -> Any) beside the inherited Parent.route(_: Any): the
        // wrapper passes the value itself, which Swift binds to the inherited overload rather than
        // wrapping it into the autoclosure, so the full call is refused, not left unchanged.
        var target = Method("route", disfavored: false, ArgOfSpec("", "@autoclosure () -> Swift.Any"));
        var inherited = Method("route", disfavored: false, Arg("", "Swift.Any"));
        var child = Host(target);
        child.ResolvedSuperclass = Host(inherited);

        var plan = SwiftOverloadCallPinning.Plan(target, _ => false, typeDatabase: null);

        Assert.True(plan.IsRefused);
        Assert.Equal("route(_:)", plan.WinningSibling);
    }

    [Fact]
    public void AutoclosureForwardedAsAValue_NoRival_IsUnchanged()
    {
        var target = Method("route", disfavored: false, ArgOfSpec("", "@autoclosure () -> Swift.Any"));
        Host(target);

        Assert.Same(SwiftCallPinPlan.Unchanged, SwiftOverloadCallPinning.Plan(target, _ => false, typeDatabase: null));
    }

    [Theory]
    [InlineData("Swift.Int", 1)]
    [InlineData("Swift.String", 0)]
    public void AutoclosureSibling_TakesWhatConvertsToItsResult(string resultType, int pins)
    {
        // choose(_: Int, options: = []) beside choose(_: @autoclosure () -> R): an autoclosure
        // parameter wraps any expression of a type that converts to R.
        var target = Method("choose", disfavored: false,
            Arg("", "Swift.Int"), Arg("options", "Swift.Array<Swift.Int>", "[]"));
        var sibling = Method("choose", disfavored: false, ArgOfSpec("", $"@autoclosure () -> {resultType}"));
        Host(target, sibling);

        var plan = SwiftOverloadCallPinning.Plan(target, arg => arg.HasDefaultArg, typeDatabase: null);

        Assert.False(plan.IsRefused);
        Assert.Equal(pins, plan.PinCount);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SpecializedCopy_IsRankedAsTheGenericDeclarationItCalls(bool isAsync)
    {
        // f<T: P>(x: T, a: = []) specialized for S, beside f(x: Any) and f(x: S, a:, b: = []):
        // spelling `a: []` shuts out the Any sibling, but the wrapper still calls the generic
        // declaration, which the concrete sibling outranks however many defaults it needs.
        var original = Method("f", disfavored: false,
            Arg("x", "τ_0_0", generic: true), Arg("a", "Swift.Array<Swift.Int>", "[]")) with { IsAsync = isAsync };
        var anySibling = Method("f", disfavored: false, Arg("x", "Swift.Any")) with { IsAsync = isAsync };
        var concreteSibling = Method("f", disfavored: false,
            Arg("x", "TestLib.S"), Arg("a", "Swift.Array<Swift.Int>"), Arg("b", "Swift.Array<Swift.Int>", "[]")) with { IsAsync = isAsync };
        Host(original, anySibling, concreteSibling);
        var specialized = original with
        {
            MangledName = "SBW_CSM_f_S",
            SpecializedFrom = original,
            CSSignature = new List<ArgumentDecl>
            {
                original.CSSignature[0],
                original.CSSignature[1] with { SwiftTypeSpec = new NamedTypeSpec("TestLib.S"), IsGeneric = false },
                original.CSSignature[2],
            },
        };

        var plan = SwiftOverloadCallPinning.Plan(specialized, arg => arg.HasDefaultArg, typeDatabase: null);

        Assert.True(plan.IsRefused);
    }

    [Theory]
    [InlineData("TestLib.Source", false)]
    [InlineData("TestLib.ImageResource", true)]
    [InlineData("TestLib.RefinedConformer", true)]
    [InlineData("TestLib.Unrecorded", true)]
    [InlineData("Foundation.URL", true)]
    public void ValueType_ReachesAnExistentialOfItsModuleOnlyThroughAConformance(string valueType, bool refused)
    {
        // retrieve(with: <value>, options: = compute()) beside retrieve(with: any Resource, options:
        // = compute()): a struct or enum converts to the existential only when it conforms, directly
        // or through a refinement. Unrecorded conformances, or a type of another module that this
        // one may extend, may conform.
        var types = TestLibDatabase();
        var target = Method("retrieve", disfavored: false,
            Arg("with", valueType), Arg("options", "Swift.Int", "compute()"));
        var sibling = Method("retrieve", disfavored: false,
            ArgOfSpec("with", "any TestLib.Resource"), Arg("options", "Swift.Int", "compute()"));
        Host(target, sibling);

        var plan = SwiftOverloadCallPinning.Plan(target, arg => arg.HasDefaultArg, types);

        Assert.Equal(refused, plan.IsRefused);
    }

    [Theory]
    [InlineData("TestLib.Source", false)]
    [InlineData("TestLib.Box", true)]
    public void Existential_ReachesNoValueType(string siblingType, bool refused)
    {
        // retrieve(with: any Resource, options: = compute()) beside retrieve(with: Source, ...): no
        // implicit conversion opens an existential into an enum, while a class may be its
        // protocol's superclass bound.
        var types = TestLibDatabase();
        var target = Method("retrieve", disfavored: false,
            ArgOfSpec("with", "any TestLib.Resource"), Arg("options", "Swift.Int", "compute()"));
        var sibling = Method("retrieve", disfavored: false,
            Arg("with", siblingType), Arg("options", "Swift.Int", "compute()"));
        Host(target, sibling);

        var plan = SwiftOverloadCallPinning.Plan(target, arg => arg.HasDefaultArg, types);

        Assert.Equal(refused, plan.IsRefused);
    }

    [Theory]
    // An existential is no function, so neither a closure parameter nor an optional one takes it.
    [InlineData("() -> Swift.Array<TestLib.Source>", false)]
    [InlineData("Swift.Optional<() -> Swift.Array<TestLib.Source>>", false)]
    // An array takes no existential either.
    [InlineData("Swift.Array<TestLib.Source>", false)]
    // A type the database does not know may alias a function type.
    [InlineData("TestLib.UnknownAlias", true)]
    public void Existential_ReachesNoFunctionParameter(string siblingType, bool refused)
    {
        // init(version: = compute(), entries: any Resource) beside init(version: = compute(), entries:
        // <sibling>): the shim omits the defaulted version and passes the existential. No implicit
        // conversion turns an existential value into a function, so the closure-taking sibling cannot
        // take the call; swiftc binds it to the existential initializer.
        var types = TestLibDatabase();
        var target = Method("init", disfavored: false,
            Arg("version", "Swift.Int", "compute()"), ArgOfSpec("entries", "any TestLib.Resource"));
        var sibling = Method("init", disfavored: false,
            Arg("version", "Swift.Int", "compute()"), ArgOfSpec("entries", siblingType));
        Host(target, sibling);

        var plan = SwiftOverloadCallPinning.Plan(target, arg => arg.HasDefaultArg, types);

        Assert.Equal(refused, plan.IsRefused);
    }

    [Theory]
    // A function conforms to no protocol of a module, so an existential of one cannot take it.
    [InlineData("any TestLib.Resource", false)]
    [InlineData("Swift.Optional<any TestLib.Resource>", false)]
    // A composition takes a function only when every member does.
    [InlineData("any TestLib.Resource & Swift.Sendable", false)]
    // Any takes a function, and so may a standard-library marker protocol (Sendable takes a
    // @Sendable function), alone or composed.
    [InlineData("Swift.Any", true)]
    [InlineData("any Swift.Sendable", true)]
    [InlineData("any Swift.Sendable & Swift.Copyable", true)]
    // An optional function is an Optional, which a module may make conform to its protocol
    // (extension Optional: Resource); only a concrete nominal type still refuses it.
    [InlineData("any TestLib.Resource", true, true)]
    [InlineData("Swift.Optional<any TestLib.Resource>", true, true)]
    [InlineData("any TestLib.Resource & Swift.Sendable", true, true)]
    [InlineData("TestLib.ImageResource", false, true)]
    public void Function_ReachesNoExistentialOfAProtocol(string siblingType, bool refused, bool optionalFunction = false)
    {
        // init(version: = compute(), entries: () -> [Source]) beside init(version: = compute(),
        // entries: <sibling>): the shim passes the closure, which only Any or a protocol a function
        // can conform to would accept. The database records the marker protocols as protocols, so
        // only their module keeps them possible targets.
        var types = TestLibDatabase();
        var swift = new ModuleTypeDatabase("Swift", "/tmp/Swift.dylib");
        foreach (var marker in new[] { "Sendable", "Copyable" })
        {
            var markerName = SwiftTypeName.FromModuleQualifiedName("Swift." + marker);
            swift.RegisterType(markerName, new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("Swift", marker),
                SwiftTypeName = markerName,
                MetadataAccessor = string.Empty,
                Flags = TypeRecordFlags.None,
                Kind = TypeRecordKind.Protocol,
            });
        }
        types.AddModuleDatabase(swift);
        var function = "() -> Swift.Array<TestLib.Source>";
        var target = Method("init", disfavored: false,
            Arg("version", "Swift.Int", "compute()"), ArgOfSpec("entries", optionalFunction ? $"Swift.Optional<{function}>" : function));
        var sibling = Method("init", disfavored: false,
            Arg("version", "Swift.Int", "compute()"), ArgOfSpec("entries", siblingType));
        Host(target, sibling);

        var plan = SwiftOverloadCallPinning.Plan(target, arg => arg.HasDefaultArg, types);

        Assert.Equal(refused, plan.IsRefused);
    }

    [Theory]
    // The SDK makes URL no sequence, so the generic initializer cannot take one.
    [InlineData("Foundation.URL", "Swift.Sequence", false)]
    // A protocol URL does conform to leaves the generic initializer able to take it.
    [InlineData("Foundation.URL", "Swift.Hashable", true)]
    [InlineData("Foundation.URL", "Foundation.ReferenceConvertible", true)]
    // Data is a sequence.
    [InlineData("Foundation.Data", "Swift.Sequence", true)]
    // No closed claim: a module importing Foundation may make it a sequence.
    [InlineData("Foundation.UnclaimedValue", "Swift.Sequence", true)]
    // Standard-library sequences, with no claim at all.
    [InlineData("Swift.String", "Swift.Sequence", true)]
    [InlineData("[Swift.Int]", "Swift.Sequence", true)]
    // A class argument may bind the parameter to a superclass, which the claim does not cover.
    [InlineData("Foundation.ClaimedClass", "Swift.Sequence", true)]
    public void ProtocolConstrainedGenericSibling_IsARivalUnlessTheArgumentCannotConform(
        string argumentType, string requirement, bool refused)
    {
        // init(input: <argument>, configuration: = Configuration()) beside init<S: <requirement>>(input:
        // S, configuration: = Configuration()) where S.Element == Sample. The wrapper leaves the
        // computed default out; Swift binds S only to the argument's own type, so the generic
        // initializer takes the call unless that type provably lacks the requirement.
        var types = ClosedConformanceDatabase(addedToUrl: null);
        var (target, _) = SessionInitializers(argumentType, requirement);

        var plan = SwiftOverloadCallPinning.Plan(target, arg => arg.HasDefaultArg, types);

        Assert.Equal(refused, plan.IsRefused);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("TestLib.Resource", false)]
    [InlineData("Swift.Sequence", true)]
    [InlineData("TestLib.SampleSequence", true)]
    [InlineData("TestLib.UnrecordedProtocol", true)]
    public void ClosedClaim_ConformancesALoadedModuleAdds_StillCount(string? added, bool refused)
    {
        // A module the generator loads (the bound one, a dependency binding) records each
        // `extension URL: P` it declares on URL's record. Such a conformance, or one to a protocol
        // refining Sequence, makes URL a sequence after all; one to a protocol whose refinements are
        // not recorded leaves the answer unknown.
        var types = ClosedConformanceDatabase(added);
        var (target, _) = SessionInitializers("Foundation.URL", "Swift.Sequence");

        var plan = SwiftOverloadCallPinning.Plan(target, arg => arg.HasDefaultArg, types);

        Assert.Equal(refused, plan.IsRefused);
    }

    [Theory]
    [InlineData("TestLib.Resource", false)]
    [InlineData("Foundation.ReferenceConvertible", true)]
    public void ClosedClaim_RulesOutAnExistentialOfAnotherModule(string protocol, bool refused)
    {
        // retrieve(with: URL, options: = compute()) beside retrieve(with: any <protocol>, options:
        // = compute()): URL converts to the existential only through a conformance.
        var types = ClosedConformanceDatabase(addedToUrl: null);
        var target = Method("retrieve", disfavored: false,
            Arg("with", "Foundation.URL"), Arg("options", "Swift.Int", "compute()"));
        var sibling = Method("retrieve", disfavored: false,
            ArgOfSpec("with", "any " + protocol), Arg("options", "Swift.Int", "compute()"));
        Host(target, sibling);

        var plan = SwiftOverloadCallPinning.Plan(target, arg => arg.HasDefaultArg, types);

        Assert.Equal(refused, plan.IsRefused);
    }

    [Theory]
    [InlineData("any Swift.Hashable", false)]
    [InlineData("τ_0_0", true)]
    public void SameModuleClaim_ListAnotherModuleExtended_ProvesNoAbsence(string siblingType, bool generic)
    {
        // The stdlib stub records no conformances for String; a loaded module's `extension
        // String: Resource` gives the record a list that is that module's, not the standard
        // library's. It must not read as "String conforms to nothing in Swift", so the Hashable
        // existential and the Hashable-constrained generic both still take the call.
        var types = new TypeDatabase();
        var swift = new ModuleTypeDatabase("Swift", "/tmp/Swift.dylib");
        RegisterRecord(swift, "Swift.String", TypeRecordKind.Struct, null);
        RegisterRecord(swift, "Swift.Hashable", TypeRecordKind.Protocol, []);
        types.AddModuleDatabase(swift);
        var testLib = new ModuleTypeDatabase("TestLib", "/tmp/TestLib.dylib");
        RegisterRecord(testLib, "TestLib.Resource", TypeRecordKind.Protocol, []);
        RegisterRecord(testLib, "Swift.String", TypeRecordKind.Struct, ["TestLib.Resource"]);
        types.AddModuleDatabase(testLib);

        var target = Method("store", disfavored: false,
            Arg("value", "Swift.String"), Arg("options", "Swift.Int", "compute()"));
        var sibling = Method("store", disfavored: false,
            generic ? Arg("value", siblingType, generic: true) : ArgOfSpec("value", siblingType),
            Arg("options", "Swift.Int", "compute()"));
        if (generic)
        {
            sibling = sibling with
            {
                GenericParameters = new List<GenericArgumentDecl>
                {
                    new("τ_0_0", "T",
                        new List<GenericParameterConformance> { new(["τ_0_0"], SwiftTypeName.FromModuleQualifiedName("Swift.Hashable"), ConformanceKind.Protocol) },
                        new List<GenericParameterConformance>()),
                },
            };
        }
        Host(target, sibling);

        var plan = SwiftOverloadCallPinning.Plan(target, arg => arg.HasDefaultArg, types);

        Assert.True(plan.IsRefused);
    }

    // ─── Row decoders: `decode<T: Cell>(_: T.Type = T.self, atIndex:)` beside a `Cell & Fast` twin ──

    [Fact]
    public void RowDecoder_RivalTheBoundTypeCannotSatisfy_IsPinnedWithTheTypesSelf()
    {
        // The specialization omits `T.Type = T.self`, so the call `decode(atIndex:)` reaches the
        // `Cell & Fast` twin too. Spelling the bound type (`Timestamp.self`) binds the twin's T to
        // it, and Timestamp's own module, which also declares Fast, lists no conformance reaching
        // Fast.
        var (general, _) = RowDecoders();

        var plan = SwiftOverloadCallPinning.Plan(
            general, arg => arg.HasDefaultArg, RowDatabase(), boundGenericType: Bind("TestLib.Timestamp"));

        Assert.False(plan.IsRefused, $"refused for {plan.WinningSibling}");
        Assert.Equal("TestLib.Timestamp.self", plan.PinFor(general.CSSignature[1]));
    }

    [Fact]
    public void RowDecoder_BoundTypeSatisfiesTheMoreConstrainedTwin_StaysRefused()
    {
        // Flag conforms to both protocols, so Swift takes the `Cell & Fast` twin for the general
        // decoder's call, spelled out or not.
        var (general, _) = RowDecoders();

        var plan = SwiftOverloadCallPinning.Plan(
            general, arg => arg.HasDefaultArg, RowDatabase(), boundGenericType: Bind("TestLib.Flag"));

        Assert.True(plan.IsRefused);
        Assert.Equal("decode(_:atIndex:)", plan.WinningSibling);
    }

    [Fact]
    public void RowDecoder_MoreConstrainedTwin_WinsWithoutAPin()
    {
        // The fast decoder repeats the general one parameter for parameter and adds a requirement,
        // so Swift ranks it first for every call both accept.
        var (_, fast) = RowDecoders();

        var plan = SwiftOverloadCallPinning.Plan(
            fast, arg => arg.HasDefaultArg, RowDatabase(), boundGenericType: Bind("TestLib.Flag"));

        Assert.False(plan.IsRefused, $"refused for {plan.WinningSibling}");
        Assert.Equal(0, plan.PinCount);
    }

    [Fact]
    public void RowDecoder_UnboundTypeParameter_StaysRefused()
    {
        // Without the binding nothing can be spelled and nothing says which T the call means.
        var (general, _) = RowDecoders();

        var plan = SwiftOverloadCallPinning.Plan(general, arg => arg.HasDefaultArg, RowDatabase());

        Assert.True(plan.IsRefused);
    }

    [Fact]
    public void RowDecoder_DefaultThatOnlyProducesTheMetatype_IsNotSpelled()
    {
        // `Timestamp.self` passes the value `log(T.self)` returns, but the omitted call also runs
        // `log`, so only a `T.self` default may be spelled from the bound type.
        var (general, _) = RowDecoders(metatypeDefault: "log(T.self)");

        var plan = SwiftOverloadCallPinning.Plan(
            general, arg => arg.HasDefaultArg, RowDatabase(), boundGenericType: Bind("TestLib.Timestamp"));

        Assert.True(plan.IsRefused);
        Assert.Null(plan.PinFor(general.CSSignature[1]));
    }

    [Theory]
    [InlineData("Swift.Int", "a conformance the module being bound adds to a type of another module")]
    [InlineData("TestLib.Fused", "a conformance through a module protocol refining Fast")]
    [InlineData("TestLib.Mystery", "a module protocol whose refinements are not recorded")]
    [InlineData("TestLib.Unlisted", "a record listing no conformances")]
    [InlineData("TestLib.Box", "a class")]
    public void RowDecoder_NoProofOfAbsence_StaysRefused(string concrete, string because)
    {
        // A type of another module: an extension adding only a conformance can go unrecorded (the
        // parser drops a foreign receiver with no members), so its list proves nothing missing.
        var (general, _) = RowDecoders();

        var plan = SwiftOverloadCallPinning.Plan(
            general, arg => arg.HasDefaultArg, RowDatabase(), boundGenericType: Bind(concrete));

        Assert.True(plan.IsRefused, because);
    }

    [Theory]
    [InlineData("TestLib.Flag", false, "a struct's metatype is no other type's")]
    [InlineData("Swift.Int", false, "a closed standard-library type's metatype is no other type's")]
    [InlineData("TestLib.Box", false, "a struct's metatype never converts to a class metatype")]
    [InlineData("TestLib.Timestamp", true, "the rival takes exactly the spelled metatype")]
    [InlineData("TestLib.Unknown", true, "a type the database does not know may be an alias of the bound type")]
    public void RowDecoder_ConcreteMetatypeRival_IsRuledOutByTheSpelledMetatype(string rivalInstance, bool refused, string because)
    {
        // The general decoder beside a concrete `decode(_: R.Type, atIndex:)`. The specialization
        // spells `Timestamp.self`, a value of type `Timestamp.Type`, which no metatype parameter of
        // another value type takes: metatypes convert only to a superclass's or an existential's.
        var (general, rival) = GeneralDecoderBesideConcreteRival(rivalInstance);

        var plan = SwiftOverloadCallPinning.Plan(
            general, arg => arg.HasDefaultArg, RowDatabase(), boundGenericType: Bind("TestLib.Timestamp"));

        Assert.True(refused == plan.IsRefused, because);
        if (refused)
            Assert.Equal(SwiftOverloadCallPinning.Describe(rival), plan.WinningSibling);
        else
            Assert.Equal("TestLib.Timestamp.self", plan.PinFor(general.CSSignature[1]));
    }

    [Theory]
    [InlineData("TestLib.Timestamp", false, "a struct's metatype is no class metatype")]
    [InlineData("TestLib.Box", true, "the class itself")]
    [InlineData("TestLib.Unknown", true, "an unknown type may be a subclass")]
    public void ConcreteClassMetatypeRival_TakesOnlyMetatypesOfClasses(string boundInstance, bool refused, string because)
    {
        var (general, _) = GeneralDecoderBesideConcreteRival("TestLib.Box");

        var plan = SwiftOverloadCallPinning.Plan(
            general, arg => arg.HasDefaultArg, RowDatabase(), boundGenericType: Bind(boundInstance));

        Assert.True(refused == plan.IsRefused, because);
    }

    /// <summary>
    /// The general row decoder beside a concrete twin <c>decode(_ type: R.Type = R.self, atIndex: Int)</c>,
    /// which the call leaving the metatype out reaches as well.
    /// </summary>
    private static (MethodDecl General, MethodDecl Rival) GeneralDecoderBesideConcreteRival(string rivalInstance)
    {
        var (general, _) = RowDecoders();
        var rival = Method("decode", disfavored: false, Arg("", rivalInstance + ".Type", rivalInstance + ".self"), Arg("atIndex", "Swift.Int")) with
        {
            ModuleDecl = general.ModuleDecl,
            Throws = true,
        };
        rival.CSSignature[0] = Arg("", rivalInstance);
        Host(general, rival);
        return (general, rival);
    }

    [Fact]
    public void RowDecoder_RivalProtocolOfAnotherModule_StaysRefused()
    {
        // A protocol of another module may gain conformers in any module that imports it, so a
        // missing entry proves nothing.
        var (general, _) = RowDecoders(fastProtocol: "Other.Fast");

        var plan = SwiftOverloadCallPinning.Plan(
            general, arg => arg.HasDefaultArg, RowDatabase(), boundGenericType: Bind("TestLib.Timestamp"));

        Assert.True(plan.IsRefused);
        Assert.Equal("decode(_:atIndex:)", plan.WinningSibling);
    }

    [Fact]
    public void ConstrainedTwin_DifferentResult_IsNotRankedByConstraints()
    {
        // Only a twin that repeats every parameter and the result is ranked by its constraints; a
        // looser sibling returning `T?` is left to the other rules, which cannot rank it.
        var (_, fast) = RowDecoders();
        var host = (ClassDecl)fast.ParentDecl!;
        var looser = Decoder(fast.ModuleDecl!, ["TestLib.Cell"],
            ArgOfSpec("", "τ_0_0.Type") with { IsGeneric = true, HasDefaultArg = true, SwiftDefaultExpression = "T.self" },
            Arg("atIndex", "Swift.Int")) with { ParentDecl = host };
        looser.CSSignature[0] = fast.CSSignature[0] with { SwiftTypeSpec = TypeSpecParser.Parse("τ_0_0?")! };
        host.Methods.Add(looser);

        var plan = SwiftOverloadCallPinning.Plan(fast, arg => arg.HasDefaultArg, RowDatabase(), boundGenericType: Bind("TestLib.Flag"));

        Assert.True(plan.IsRefused);
    }

    [Fact]
    public void ConstrainedTwin_DefaultingOtherPositions_IsNotRankedByConstraints()
    {
        // `f<T: Cell & Fast>(_: Int = 0, _: Int, type: T.Type = T.self)` beside
        // `f<T: Cell>(_: Int, _: Int = 0, type: T.Type = T.self)`: the shortened call `f(n)` fills
        // the second parameter of one and the first of the other, so the looser one can win it.
        var module = RowDecoders().General.ModuleDecl!;
        ArgumentDecl Metatype() => ArgOfSpec("type", "τ_0_0.Type") with { IsGeneric = true, HasDefaultArg = true, SwiftDefaultExpression = "T.self" };
        var target = Decoder(module, ["TestLib.Cell", "TestLib.Fast"], Arg("", "Swift.Int", "0"), Arg("", "Swift.Int"), Metatype());
        var sibling = Decoder(module, ["TestLib.Cell"], Arg("", "Swift.Int"), Arg("", "Swift.Int", "0"), Metatype());
        Host(target, sibling);

        var plan = SwiftOverloadCallPinning.Plan(target, arg => arg.HasDefaultArg, RowDatabase(), boundGenericType: Bind("TestLib.Flag"));

        Assert.True(plan.IsRefused);
    }

    [Fact]
    public void ConstrainedTwin_DefaultBindingTheTypeParameter_IsNotRankedByConstraints()
    {
        // `decode<T: Cell & Fast>(_: T.Type = Flag.self, …)` binds T to Flag when the type is left
        // out, so a call expecting Pair, which conforms to both too, can only be the `T.self`
        // sibling's.
        var module = RowDecoders().General.ModuleDecl!;
        ArgumentDecl Metatype(string defaultText) => ArgOfSpec("", "τ_0_0.Type") with { IsGeneric = true, HasDefaultArg = true, SwiftDefaultExpression = defaultText };
        var target = Decoder(module, ["TestLib.Cell", "TestLib.Fast"], Metatype("TestLib.Flag.self"), Arg("atIndex", "Swift.Int"));
        var sibling = Decoder(module, ["TestLib.Cell"], Metatype("T.self"), Arg("atIndex", "Swift.Int"));
        Host(target, sibling);

        var plan = SwiftOverloadCallPinning.Plan(target, arg => arg.HasDefaultArg, RowDatabase(), boundGenericType: Bind("TestLib.Pair"));

        Assert.True(plan.IsRefused);
    }

    [Fact]
    public void ConstrainedTwin_SameDefaultThatDependsOnContext_IsNotRankedByConstraints()
    {
        // `pick()` reads the same on both but a constrained extension may overload it, so it may
        // bind T differently on each side.
        var module = RowDecoders().General.ModuleDecl!;
        ArgumentDecl Metatype() => ArgOfSpec("", "τ_0_0.Type") with { IsGeneric = true, HasDefaultArg = true, SwiftDefaultExpression = "pick()" };
        var target = Decoder(module, ["TestLib.Cell", "TestLib.Fast"], Metatype(), Arg("atIndex", "Swift.Int"));
        var sibling = Decoder(module, ["TestLib.Cell"], Metatype(), Arg("atIndex", "Swift.Int"));
        Host(target, sibling);

        var plan = SwiftOverloadCallPinning.Plan(target, arg => arg.HasDefaultArg, RowDatabase(), boundGenericType: Bind("TestLib.Pair"));

        Assert.True(plan.IsRefused);
    }

    private static Func<string, string?> Bind(string concrete) => name => name == "τ_0_0" ? concrete : null;

    /// <summary>
    /// <c>decode&lt;T: Cell&gt;(_ type: T.Type = T.self, atIndex: Int) throws -&gt; T</c> and its
    /// twin constrained to <c>Cell &amp; Fast</c>, on a row class of module TestLib.
    /// </summary>
    private static (MethodDecl General, MethodDecl Fast) RowDecoders(string fastProtocol = "TestLib.Fast", string metatypeDefault = "T.self")
    {
        var module = new ModuleDecl
        {
            Name = "TestLib",
            Dependencies = new List<string>(),
            Types = new List<TypeDecl>(),
            Methods = new List<MethodDecl>(),
            Properties = new List<PropertyDecl>(),
            Protocols = new List<ProtocolDecl>(),
            ParentDecl = null,
            ModuleDecl = null,
        };
        ArgumentDecl[] Parameters() =>
        [
            ArgOfSpec("", "τ_0_0.Type") with { IsGeneric = true, HasDefaultArg = true, SwiftDefaultExpression = metatypeDefault },
            Arg("atIndex", "Swift.Int"),
        ];
        var general = Decoder(module, ["TestLib.Cell"], Parameters());
        var fast = Decoder(module, ["TestLib.Cell", fastProtocol], Parameters());
        Host(general, fast);
        return (general, fast);
    }

    /// <summary>A throwing method <c>decode&lt;T: requirements…&gt;(parameters) -&gt; T</c> of <paramref name="module"/>.</summary>
    private static MethodDecl Decoder(ModuleDecl module, string[] requirements, params ArgumentDecl[] parameters)
    {
        var t = new GenericArgumentDecl("τ_0_0", "T",
            requirements.Select(r => new GenericParameterConformance(["τ_0_0"], SwiftTypeName.FromModuleQualifiedName(r), ConformanceKind.Protocol)).ToList(),
            new List<GenericParameterConformance>());
        var decoder = Method("decode", disfavored: false, parameters) with
        {
            GenericParameters = new List<GenericArgumentDecl> { t },
            RawGenericSig = "<τ_0_0 where " + string.Join(", ", requirements.Select(r => "τ_0_0 : " + r)) + ">",
            ModuleDecl = module,
            Throws = true,
        };
        decoder.CSSignature[0] = new ArgumentDecl
        {
            Name = "", PrivateName = "", SwiftTypeSpec = new NamedTypeSpec("τ_0_0"), IsInOut = false, IsGeneric = true, ParentDecl = null, ModuleDecl = null,
        };
        return decoder;
    }

    /// <summary>
    /// Swift.Int as the standard library records it plus the conformance module TestLib adds
    /// (<c>extension Int: Cell</c>), and TestLib's own conformers and protocols.
    /// </summary>
    private static TypeDatabase RowDatabase()
    {
        var types = new TypeDatabase();
        var swift = new ModuleTypeDatabase("Swift", "/tmp/Swift.dylib");
        RegisterRecord(swift, "Swift.Int", TypeRecordKind.Struct, ["Swift.Hashable"]);
        RegisterRecord(swift, "Swift.Hashable", TypeRecordKind.Protocol, []);
        types.AddModuleDatabase(swift);
        var testLib = new ModuleTypeDatabase("TestLib", "/tmp/TestLib.dylib");
        RegisterRecord(testLib, "TestLib.Cell", TypeRecordKind.Protocol, []);
        RegisterRecord(testLib, "TestLib.Fast", TypeRecordKind.Protocol, []);
        RegisterRecord(testLib, "TestLib.FastCell", TypeRecordKind.Protocol, ["TestLib.Cell", "TestLib.Fast"]);
        RegisterRecord(testLib, "TestLib.Opaque", TypeRecordKind.Protocol, null);
        RegisterRecord(testLib, "Swift.Int", TypeRecordKind.Struct, ["Swift.Hashable", "TestLib.Cell"]);
        RegisterRecord(testLib, "TestLib.Timestamp", TypeRecordKind.Struct, ["TestLib.Cell"]);
        RegisterRecord(testLib, "TestLib.Flag", TypeRecordKind.Struct, ["TestLib.Cell", "TestLib.Fast"]);
        RegisterRecord(testLib, "TestLib.Pair", TypeRecordKind.Struct, ["TestLib.Cell", "TestLib.Fast"]);
        RegisterRecord(testLib, "TestLib.Fused", TypeRecordKind.Struct, ["TestLib.FastCell"]);
        RegisterRecord(testLib, "TestLib.Mystery", TypeRecordKind.Struct, ["TestLib.Cell", "TestLib.Opaque"]);
        RegisterRecord(testLib, "TestLib.Unlisted", TypeRecordKind.Struct, null);
        RegisterRecord(testLib, "TestLib.Box", TypeRecordKind.Class, ["TestLib.Cell"]);
        types.AddModuleDatabase(testLib);
        return types;
    }

    private static void RegisterRecord(ModuleTypeDatabase db, string name, TypeRecordKind kind, string[]? conformances)
    {
        var swiftName = SwiftTypeName.FromModuleQualifiedName(name);
        db.RegisterType(swiftName, new TypeRecord
        {
            CSharpTypeName = CSharpTypeName.FromNamespaceAndName(swiftName.Module, swiftName.Name),
            SwiftTypeName = swiftName,
            MetadataAccessor = string.Empty,
            Flags = TypeRecordFlags.None,
            Kind = kind,
            ProtocolConformances = conformances?.Select(SwiftTypeName.FromModuleQualifiedName).ToList(),
        });
    }

    [Fact]
    public async Task BundledFoundationDatabase_KeepsTheUrlInitializerBesideAGenericSequenceOne()
    {
        // The same pair resolved through the generator's own Foundation database.
        var types = new TypeDatabase();
        var dbDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Swift");
        await types.LoadModuleDatabaseFromFile(Path.Combine(dbDir, "SwiftDatabase.xml"));
        await types.LoadModuleDatabaseFromFile(Path.Combine(dbDir, "FoundationDatabase.xml"));
        var (target, _) = SessionInitializers("Foundation.URL", "Swift.Sequence");

        var plan = SwiftOverloadCallPinning.Plan(target, arg => arg.HasDefaultArg, types);

        Assert.False(plan.IsRefused, $"the default-omitting call was refused for {plan.WinningSibling}");
    }

    /// <summary>
    /// <c>init(input: &lt;argumentType&gt;, configuration: Configuration = Configuration())</c> beside
    /// <c>init&lt;S: &lt;requirement&gt;&gt;(input: S, configuration: Configuration = Configuration())
    /// where S.Element == Sample</c>.
    /// </summary>
    private static (MethodDecl Target, MethodDecl Sibling) SessionInitializers(string argumentType, string requirement)
    {
        var target = Method("init", disfavored: false,
            ArgOfSpec("input", argumentType), Arg("configuration", "TestLib.Configuration", "Configuration()")) with
        {
            IsConstructor = true,
        };
        var element = new GenericArgumentDecl("τ_0_0", "S",
            new List<GenericParameterConformance>
            {
                new(["τ_0_0"], SwiftTypeName.FromModuleQualifiedName(requirement), ConformanceKind.Protocol),
            },
            new List<GenericParameterConformance>
            {
                new(["τ_0_0", "Element"], SwiftTypeName.FromModuleQualifiedName("TestLib.Sample"), ConformanceKind.ConcreteType),
            });
        var sibling = Method("init", disfavored: false,
            Arg("input", "τ_0_0", generic: true), Arg("configuration", "TestLib.Configuration", "Configuration()")) with
        {
            IsConstructor = true,
            GenericParameters = new List<GenericArgumentDecl> { element },
        };
        Host(target, sibling);
        return (target, sibling);
    }

    /// <summary>
    /// Foundation value types with closed conformance claims (URL's as the SDK records it, Data's
    /// with the collection protocols), one without a claim, a class with one, and TestLib protocols.
    /// <paramref name="addedToUrl"/> is a conformance a loaded module adds to URL.
    /// </summary>
    private static TypeDatabase ClosedConformanceDatabase(string? addedToUrl)
    {
        var types = TestLibDatabase(withFoundation: false);
        var foundation = new ModuleTypeDatabase("Foundation", "/tmp/Foundation.dylib");
        void Register(string name, TypeRecordKind kind, TypeRecordFlags flags, string[]? closed, params string[]? conformances)
        {
            var swiftName = SwiftTypeName.FromModuleQualifiedName($"Foundation.{name}");
            foundation.RegisterType(swiftName, new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("Foundation", name),
                SwiftTypeName = swiftName,
                MetadataAccessor = string.Empty,
                Flags = flags,
                Kind = kind,
                ProtocolConformances = conformances?.Select(SwiftTypeName.FromModuleQualifiedName).ToList(),
                ClosedConformances = closed?.ToHashSet(StringComparer.Ordinal),
            });
        }
        string[] url =
        [
            "Swift.Copyable", "Swift.Escapable", "Swift.Equatable", "Swift.Hashable", "Swift.Sendable",
            "Swift.SendableMetatype", "Swift.Encodable", "Swift.Decodable", "Swift.CustomStringConvertible",
            "Swift.CustomDebugStringConvertible", "Swift._ObjectiveCBridgeable", "Foundation.ReferenceConvertible",
        ];
        Register("URL", TypeRecordKind.Struct, TypeRecordFlags.ObjCBridgeable, url, addedToUrl == null ? null : [addedToUrl]);
        Register("Data", TypeRecordKind.Struct, TypeRecordFlags.ObjCBridgeable,
            ["Swift.Copyable", "Swift.Escapable", "Swift.Sequence", "Swift.Collection", "Swift.Hashable"], null);
        Register("UnclaimedValue", TypeRecordKind.Struct, TypeRecordFlags.None, null, "Swift.Hashable");
        Register("ClaimedClass", TypeRecordKind.Class, TypeRecordFlags.None, ["Swift.Copyable", "Swift.Escapable"], null);
        Register("ReferenceConvertible", TypeRecordKind.Protocol, TypeRecordFlags.None, null,
            "Swift.Hashable", "Swift.CustomStringConvertible");
        types.AddModuleDatabase(foundation);
        return types;
    }

    private static TypeDatabase TestLibDatabase(bool withFoundation = true)
    {
        var types = new TypeDatabase();
        var testLib = new ModuleTypeDatabase("TestLib", "/tmp/TestLib.dylib");
        void Register(ModuleTypeDatabase db, string module, string name, TypeRecordKind kind, params string[]? conformances)
        {
            var swiftName = SwiftTypeName.FromModuleQualifiedName($"{module}.{name}");
            db.RegisterType(swiftName, new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName(module, name),
                SwiftTypeName = swiftName,
                MetadataAccessor = string.Empty,
                Flags = TypeRecordFlags.None,
                Kind = kind,
                ProtocolConformances = conformances?.Select(SwiftTypeName.FromModuleQualifiedName).ToList(),
            });
        }
        Register(testLib, "TestLib", "Resource", TypeRecordKind.Protocol, "Swift.Sendable");
        Register(testLib, "TestLib", "RefinedResource", TypeRecordKind.Protocol, "TestLib.Resource");
        Register(testLib, "TestLib", "Source", TypeRecordKind.Enum, "Swift.Sendable", "Swift.Hashable");
        Register(testLib, "TestLib", "ImageResource", TypeRecordKind.Struct, "TestLib.Resource");
        Register(testLib, "TestLib", "RefinedConformer", TypeRecordKind.Struct, "TestLib.RefinedResource");
        Register(testLib, "TestLib", "Unrecorded", TypeRecordKind.Struct, null);
        Register(testLib, "TestLib", "Box", TypeRecordKind.Class);
        Register(testLib, "TestLib", "SampleSequence", TypeRecordKind.Protocol, "Swift.Sequence");
        types.AddModuleDatabase(testLib);
        if (!withFoundation)
            return types;
        var foundation = new ModuleTypeDatabase("Foundation", "/tmp/Foundation.dylib");
        Register(foundation, "Foundation", "URL", TypeRecordKind.Struct);
        types.AddModuleDatabase(foundation);
        return types;
    }

    [Fact]
    public void SpecializedCopy_IsNotItsOwnRival()
    {
        // A synthesized copy of the target (rewritten symbol, substituted types) is resolved
        // through SpecializedFrom, so the original declaration in the member list never competes
        // with the call it is the target of.
        var original = Method("create", disfavored: false,
            Arg("grid", "Swift.String"), Arg("options", "TestLib.Options", "[]"), Arg("using", "τ_0_0", generic: true));
        Host(original);
        var specialized = original with
        {
            MangledName = "SBW_CSM_specialized",
            SpecializedFrom = original,
            CSSignature = new List<ArgumentDecl>
            {
                original.CSSignature[0], original.CSSignature[1], original.CSSignature[2],
                original.CSSignature[3] with { SwiftTypeSpec = new NamedTypeSpec("TestLib.Column"), IsGeneric = false },
            },
        };

        var plan = SwiftOverloadCallPinning.Plan(specialized, arg => arg.HasDefaultArg, typeDatabase: null);

        Assert.Same(SwiftCallPinPlan.Unchanged, plan);
    }

    private static List<ArgumentDecl> WithResult(string resultType, params ArgumentDecl[] args)
    {
        var signature = new List<ArgumentDecl>
        {
            new() { Name = "", PrivateName = "", SwiftTypeSpec = new NamedTypeSpec(resultType), IsInOut = false, IsGeneric = false, ParentDecl = null, ModuleDecl = null },
        };
        signature.AddRange(args);
        return signature;
    }

    private static ArgumentDecl ArgOfSpec(string label, string type)
    {
        var arg = Arg(label, "Swift.Int");
        arg.SwiftTypeSpec = TypeSpecParser.Parse(type)!;
        return arg;
    }

    private static ArgumentDecl Arg(
        string label, string type, string? defaultExpr = null, bool generic = false, bool? hasDefault = null) => new()
        {
            Name = label,
            PrivateName = label,
            SwiftTypeSpec = new NamedTypeSpec(type),
            HasDefaultArg = hasDefault ?? defaultExpr != null,
            SwiftDefaultExpression = defaultExpr,
            IsInOut = false,
            IsGeneric = generic,
            ParentDecl = null,
            ModuleDecl = null,
        };

    private static int _symbol;

    private static MethodDecl Method(string name, bool disfavored, params ArgumentDecl[] args)
    {
        var signature = new List<ArgumentDecl>
        {
            new() { Name = "", PrivateName = "", SwiftTypeSpec = TupleTypeSpec.Empty, IsInOut = false, IsGeneric = false, ParentDecl = null, ModuleDecl = null },
        };
        signature.AddRange(args);
        return new MethodDecl
        {
            Name = name,
            ParentDecl = null,
            ModuleDecl = null,
            MangledName = $"$s7TestLib4HostC{name}{Interlocked.Increment(ref _symbol)}",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false,
            GenericParameters = new List<GenericArgumentDecl>(),
            CSSignature = signature,
            AvailabilityAnnotations = null,
            IsDisfavoredOverload = disfavored,
        };
    }

    private static ClassDecl Host(params MethodDecl[] methods)
    {
        var host = new ClassDecl
        {
            Name = "Host",
            ParentDecl = null,
            ModuleDecl = null,
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestLib.Host"),
            MangledName = "",
            GenericParameters = new List<GenericArgumentDecl>(),
            Properties = new List<PropertyDecl>(),
            Methods = methods.ToList(),
            Types = new List<TypeDecl>(),
            Operators = new List<OperatorDecl>(),
            Conformances = new List<TypeConformance>(),
            AvailabilityAnnotations = null,
            IsFinal = true,
        };
        foreach (var method in methods)
            method.ParentDecl = host;
        return host;
    }
}
