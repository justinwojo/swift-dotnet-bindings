// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using BindingsGeneration;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.Extensions.Logging.Abstractions;
using Swift.Runtime;
using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// An overload set whose members are each valid can still leave a consumer's call ambiguous
/// (CS0121): when two members carry C# optional tails over the same leading parameters, a call that
/// stops inside both tails binds neither better. These tests emit real overload sets and ask the C#
/// compiler what a consumer's call binds to, against the members' emitted parameter lists.
/// </summary>
public class OverlappingOptionalTailTests
{
    [Fact]
    public void OverlappingTails_ShortCallsBindTheShorterMethod()
    {
        // pick(_:scale:) and pick(_:scale:offset:): Swift binds pick(1) and pick(1, scale: 3) to
        // the shorter declaration. In C# both members accepted Pick(1) and Pick(1, 3) with a default
        // left over, so neither was better (CS0121). The longer member's overlapping default becomes
        // required, which keeps Swift's choice; its value stays in Swift.
        var type = NewClass("Picker");
        type.Methods.Add(Method(type, "pick", Arg("value", "Swift.Int32"), Arg("scale", "Swift.Int32", "2")));
        type.Methods.Add(Method(type, "pick", Arg("value", "Swift.Int32"), Arg("scale", "Swift.Int32", "2"), Arg("offset", "Swift.Int32", "5")));

        AssertCallsBind(EmitClass(type), "Picker", "Pick",
            ("t.Pick(1)", 2), ("t.Pick(1, 3)", 2), ("t.Pick(1, 3, 4)", 3));
    }

    [Fact]
    public void OverlappingTails_CancellationTokenTailCountsAsAnOptionalTail()
    {
        // read(_:) has no Swift default, but its async projection appends an optional
        // CancellationToken, so ReadAsync(7) stopped inside both members' tails.
        var type = NewClass("Reader");
        type.Methods.Add(Method(type, "read", isAsync: true, Arg("id", "Swift.Int32")));
        type.Methods.Add(Method(type, "read", isAsync: true, Arg("id", "Swift.Int32"), Arg("retries", "Swift.Int32", "3")));

        AssertCallsBind(EmitClass(type), "Reader", "ReadAsync",
            ("t.ReadAsync(7)", 2), ("t.ReadAsync(7, 5)", 3), ("t.ReadAsync(7, 5, default)", 3));
    }

    [Fact]
    public void OverlappingTails_ShortCallsBindTheShorterInitializer()
    {
        var type = NewClass("Counter");
        type.Methods.Add(Init(type, Arg("seed", "Swift.Int32"), Arg("step", "Swift.Int32", "1")));
        type.Methods.Add(Init(type, Arg("seed", "Swift.Int32"), Arg("step", "Swift.Int32", "1"), Arg("limit", "Swift.Int32", "10")));

        AssertCallsBind(EmitClass(type), "Counter", "Counter",
            ("new Counter(5)", 2), ("new Counter(5, 2)", 2), ("new Counter(5, 2, 30)", 3));
    }

    [Fact]
    public void OverlappingTails_EqualArityMembersRequireTheDivergingArgument()
    {
        // blend(_:weight:) and blend(_:scale:) diverge at their defaulted position, so Blend(1)
        // fits both equally; Swift rejects blend(1) as ambiguous too. Both members now require the
        // second argument, and a full call binds by its type.
        var type = NewClass("Mixer");
        type.Methods.Add(Method(type, "blend", Arg("a", "Swift.Int32"), Arg("weight", "Swift.Int32", "1")));
        type.Methods.Add(Method(type, "blend", Arg("a", "Swift.Int32"), Arg("scale", "Swift.Double", "1.5")));
        var emitted = EmitClass(type);

        AssertCallsBind(emitted, "Mixer", "Blend", ("t.Blend(1, 4)", 2), ("t.Blend(1, 2.5)", 2));
        var errors = CompileProbe(emitted, "Mixer", "Blend", ["t.Blend(1)"]).Errors;
        Assert.DoesNotContain(errors, e => e.Id == "CS0121");
        Assert.NotEmpty(errors);
    }

    [Fact]
    public void SeparatedMembers_KeepTheirDefaults()
    {
        // Negative control: the two tails sit behind different leading types, so no call reaches both
        // and neither member's defaults change.
        var type = NewClass("Tuner");
        type.Methods.Add(Method(type, "tune", Arg("value", "Swift.Int32"), Arg("scale", "Swift.Int32", "2")));
        type.Methods.Add(Method(type, "tune", Arg("value", "Swift.Double"), Arg("scale", "Swift.Int32", "2"), Arg("offset", "Swift.Int32", "5")));
        var emitted = EmitClass(type);

        AssertCallsBind(emitted, "Tuner", "Tune", ("t.Tune(1)", 2), ("t.Tune(1.5)", 3), ("t.Tune(1.5, 2)", 3));
        var tunes = PublicMembers(emitted, "Tuner", "Tune").ToList();
        Assert.Equal(3, tunes.Sum(m => m.ParameterList.Parameters.Count(p => p.Default != null)));
    }

    [Fact]
    public void OverlappingTails_AsyncInitializerFactoryAndSameNamedMethodShareOneSet()
    {
        // init(id:) async emits as the static factory CreateAsync(int, CancellationToken = default),
        // the same C# name as a static createAsync(id:mode:), so CreateAsync(1) reached both with a
        // default left over. They are one overload set, whatever Swift kind each comes from.
        var type = NewClass("Session");
        type.Methods.Add(Member(type, "init", isConstructor: true, isAsync: true, isStatic: true, [Arg("id", "Swift.Int32")]));
        type.Methods.Add(Member(type, "createAsync", isConstructor: false, isAsync: false, isStatic: true,
            [Arg("id", "Swift.Int32"), Arg("mode", "Swift.Int32", "0")]));
        var db = CreateTypeDatabase(type);

        Assert.Equal(2, OverloadDefaultFloor.RequiredFloor(type.Methods[1], db));
        Assert.Equal(0, OverloadDefaultFloor.RequiredFloor(type.Methods[0], db));
    }

    [Fact]
    public void OverlappingTails_FreeFunctionsAreGroupedUnderTheirDisambiguatedNames()
    {
        // tune(left:step:) and tune(right:step:) project alike, so both are renamed from their labels;
        // tune(left:step:) emits as TuneLeftStep, beside the natural tuneLeftStep(_:step:extent:).
        var module = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var left = FreeFunction(module, "tune", Arg("left", "Swift.Int32"), Arg("step", "Swift.Int32", "1"));
        var right = FreeFunction(module, "tune", Arg("right", "Swift.Int32"), Arg("step", "Swift.Int32", "1"));
        var natural = FreeFunction(module, "tuneLeftStep", Arg("value", "Swift.Int32"), Arg("step", "Swift.Int32", "1"), Arg("extent", "Swift.Int32", "2"));
        var db = CreateTypeDatabase();

        Assert.Equal(2, OverloadDefaultFloor.RequiredFloor(natural, db));
        Assert.Equal(0, OverloadDefaultFloor.RequiredFloor(left, db));
        Assert.Equal(0, OverloadDefaultFloor.RequiredFloor(right, db));
    }

    [Fact]
    public void SeparatedMembers_ByRefPositionKeepTheirDefaults()
    {
        // Adjust(int value, int scale = 1) and Adjust(ref int value, string tag = "x"): a value
        // argument is no argument for the ref parameter, so no call reaches both.
        var type = NewClass("Dial");
        var inout = Arg("value", "Swift.Int32");
        inout.IsInOut = true;
        type.Methods.Add(Method(type, "adjust", Arg("value", "Swift.Int32"), Arg("scale", "Swift.Int32", "1")));
        type.Methods.Add(Method(type, "adjust", inout, Arg("tag", "Swift.Double", "1.5")));
        var db = CreateTypeDatabase(type);

        Assert.Equal(0, OverloadDefaultFloor.RequiredFloor(type.Methods[0], db));
        Assert.Equal(0, OverloadDefaultFloor.RequiredFloor(type.Methods[1], db));
    }

    [Fact]
    public void Floors_FollowTheEmissionAttemptsEmittingSet()
    {
        // A recovery retry that denies the shorter member leaves the longer one alone in its set, so
        // the retry's floor must not be the previous attempt's.
        var type = NewClass("Picker");
        var shorter = Method(type, "pick", Arg("value", "Swift.Int32"), Arg("scale", "Swift.Int32", "2"));
        var longer = Method(type, "pick", Arg("value", "Swift.Int32"), Arg("scale", "Swift.Int32", "2"), Arg("offset", "Swift.Int32", "5"));
        type.Methods.Add(shorter);
        type.Methods.Add(longer);
        var db = CreateTypeDatabase(type);

        using (EmissionAttempt.Begin(new EmitterPoisonList()))
            Assert.Equal(2, OverloadDefaultFloor.RequiredFloor(longer, db));

        var poison = new EmitterPoisonList();
        poison.Record(EmitterFaultRecord.ForRecoveryWithdrawal(DeclIdFactory.ForMethod(shorter), RecoveryScope.LeafApi, "denied"));
        using (EmissionAttempt.Begin(poison))
            Assert.Equal(0, OverloadDefaultFloor.RequiredFloor(longer, db));
    }

    [Fact]
    public void TrimmedInitializer_EmittedBesideAnUnrelatedNamedTypeInitializer()
    {
        // init(model:options:) omits a default C# cannot express, so it gets the trimmed form
        // Canvas(Model). Its one-parameter sibling takes a struct, and no argument converts to Model
        // and to it, so the trimmed form is a distinct overload. By projected name both are just "a
        // named type", which used to withhold it.
        var type = NewClass("Canvas");
        type.Methods.Add(Init(type, Arg("frame", "TestModule.Frame")));
        type.Methods.Add(Init(type, Arg("model", "TestModule.Model"), Arg("options", "TestModule.Options", "Options()")));
        var emitted = EmitClass(type, ("Frame", TypeRecordKind.Struct), ("Model", TypeRecordKind.Class), ("Options", TypeRecordKind.Struct));

        var ctors = PublicMembers(emitted, "Canvas", "Canvas")
            .Select(c => string.Join(",", c.ParameterList.Parameters.Select(p => p.Type!.ToString().Split('.').Last())))
            .ToHashSet();
        Assert.Contains("Model", ctors);
        Assert.Contains("Frame", ctors);
        Assert.Contains("Model,Options", ctors);
        Assert.True(ctors.Count == 3, string.Join(" | ", ctors));
    }

    [Fact]
    public void TrimmedInitializer_StillDeclinedBesideAnInitializerItCannotBeToldFrom()
    {
        // Negative control: Canvas(Model) beside Canvas(SubModel), where SubModel derives from Model.
        // A SubModel argument converts to both, so the pair is not separated by type; the trimmed
        // form stays declined rather than tie a consumer's call.
        var type = NewClass("Canvas");
        type.Methods.Add(Init(type, Arg("sub", "TestModule.SubModel")));
        type.Methods.Add(Init(type, Arg("model", "TestModule.Model"), Arg("options", "TestModule.Options", "Options()")));
        var emitted = EmitClass(type, ("SubModel", TypeRecordKind.Class), ("Model", TypeRecordKind.Class), ("Options", TypeRecordKind.Struct));

        var arities = PublicMembers(emitted, "Canvas", "Canvas").Select(c => c.ParameterList.Parameters.Count).OrderBy(n => n).ToList();
        Assert.Equal([1, 2], arities);
    }

    [Fact]
    public void TrimmedInitializer_EmittedBesideAReorderedInitializerNoCallFitsBoth()
    {
        // Canvas(int a, int b), trimmed from init(a:b:options:), beside init(b: Bool, a: Int64). A
        // positional call differs at the bool; a named call puts both ints into the one long `a`, or
        // an int into the bool `b`. No call fits both, so the trimmed form is a distinct overload.
        var type = NewClass("Canvas");
        type.Methods.Add(Init(type, Arg("a", "Swift.Int32"), Arg("b", "Swift.Int32"), Arg("options", "TestModule.Options", "Options()")));
        type.Methods.Add(Init(type, Arg("b", "Swift.Bool"), Arg("a", "Swift.Int64")));
        var emitted = EmitClass(type, ("Options", TypeRecordKind.Struct));

        AssertCallsBindParameters(emitted, "Canvas", "Canvas", "namespace TestModule { public struct Options { } }",
            ("new Canvas(1, 2)", "a,b"),
            ("new Canvas(b: 2, a: 1)", "a,b"),
            ("new Canvas(true, 1L)", "b,a"),
            ("new Canvas(a: 1L, b: true)", "b,a"));
    }

    [Fact]
    public void OverlappingTails_ShorterArityNoSiblingTakes_StaysCallable()
    {
        // init(key:extra:size:flag:) and init(key:tag:extra:flag:) agree on their first two positions
        // by overload identity (an optional class and the bare class are one C# parameter type), so a
        // two-argument call reaches both, and both make their second-and-third arguments required. A
        // one-argument call reaches only the first initializer, in Swift and in C#: it must stay
        // callable and keep Swift's defaults. A three-argument call diverges at the third position, so
        // the size stays passable.
        var type = NewClass("Sealer");
        type.Methods.Add(Init(type, Arg("key", "Swift.Int32"), Arg("extra", "Swift.Optional<TestModule.Blob>", "nil"),
            Arg("size", "Swift.Int32", "16"), Arg("flag", "Swift.Bool", "false")));
        type.Methods.Add(Init(type, Arg("key", "Swift.Int32"), Arg("tag", "TestModule.Blob"),
            Arg("extra", "Swift.Optional<TestModule.Blob>", "nil"), Arg("flag", "Swift.Bool", "false")));
        var (emitted, swift) = EmitClassWithSwift(type, ("Blob", TypeRecordKind.Class));
        const string blob = "namespace TestModule { public class Blob { } }";

        AssertCallsBindParameters(emitted, "Sealer", "Sealer", blob,
            ("new Sealer(1)", "key"),
            ("new Sealer(1, null, 12)", "key,extra,size,flag"),
            ("new Sealer(1, new TestModule.Blob(), 12, true)", "key,extra,size,flag"),
            ("new Sealer(1, new TestModule.Blob(), null)", "key,tag,extra,flag"),
            ("new Sealer(1, new TestModule.Blob(), null, true)", "key,tag,extra,flag"));

        // The one-argument form reaches the first initializer, leaving every default to Swift.
        Assert.Contains("Sealer(key: key)", swift, StringComparison.Ordinal);

        // The two-argument call is the one both initializers take: it is refused, not left ambiguous.
        var errors = CompileProbe(emitted, "Sealer", "Sealer", ["new Sealer(1, new TestModule.Blob())"], blob).Errors;
        Assert.DoesNotContain(errors, e => e.Id == "CS0121");
        Assert.NotEmpty(errors);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void OverlappingTails_ShorterArityNoSiblingTakes_StaysCallableOnMethods(bool isAsync, bool isStatic)
    {
        // The initializer shape above as seal(key:extra:size:flag:) and seal(key:tag:extra:flag:): an
        // instance method, an async one (whose trailing CancellationToken stays optional on every
        // form) and a static one.
        var type = NewClass("Sealer");
        type.Methods.Add(Member(type, "seal", isConstructor: false, isAsync, isStatic,
            [Arg("key", "Swift.Int32"), Arg("extra", "Swift.Optional<TestModule.Blob>", "nil"),
             Arg("size", "Swift.Int32", "16"), Arg("flag", "Swift.Bool", "false")]));
        type.Methods.Add(Member(type, "seal", isConstructor: false, isAsync, isStatic,
            [Arg("key", "Swift.Int32"), Arg("tag", "TestModule.Blob"),
             Arg("extra", "Swift.Optional<TestModule.Blob>", "nil"), Arg("flag", "Swift.Bool", "false")]));
        var (emitted, swift) = EmitClassWithSwift(type, ("Blob", TypeRecordKind.Class));
        const string blob = "namespace TestModule { public class Blob { } }";
        string name = isAsync ? "SealAsync" : "Seal";
        string receiver = isStatic ? "Sealer" : "t";
        string ct = isAsync ? ",cancellationToken" : "";

        AssertCallsBindParameters(emitted, "Sealer", name, blob,
            ($"{receiver}.{name}(1)", "key" + ct),
            ($"{receiver}.{name}(1, null, 12)", "key,extra,size,flag" + ct),
            ($"{receiver}.{name}(1, new TestModule.Blob(), null)", "key,tag,extra,flag" + ct));
        Assert.Contains("seal(key: key)", swift, StringComparison.Ordinal);

        var errors = CompileProbe(emitted, "Sealer", name, [$"{receiver}.{name}(1, new TestModule.Blob())"], blob).Errors;
        Assert.DoesNotContain(errors, e => e.Id == "CS0121");
        Assert.NotEmpty(errors);
    }

    [Fact]
    public void RecoverableArities_ExcludeWhatASiblingDeclarationTakes()
    {
        // join(_:sep:tail:) and join(_:sep:mark:) agree on two positions and both default from the
        // second, so both lose their one- and two-argument calls; each sibling takes them, so neither
        // gets one back. join(_:sep:tail:) beside join(_:tag:end:), which requires two arguments,
        // loses only the two-argument call to it and gets the one-argument call back.
        var module = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var tail = FreeFunction(module, "join", Arg("head", "Swift.Int32"), Arg("sep", "Swift.Int32", "1"), Arg("tail", "Swift.Int32", "2"));
        var mark = FreeFunction(module, "join", Arg("head", "Swift.Int32"), Arg("sep", "Swift.Int32", "1"), Arg("mark", "Swift.Double", "2"));
        var db = CreateTypeDatabase();
        Assert.Equal(3, OverloadDefaultFloor.RequiredFloor(tail, db));
        Assert.Empty(OverloadDefaultFloor.RecoverableArities(tail, db));
        Assert.Empty(OverloadDefaultFloor.RecoverableArities(mark, db));

        var other = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var shorter = FreeFunction(other, "join", Arg("head", "Swift.Int32"), Arg("sep", "Swift.Int32", "1"), Arg("tail", "Swift.Int32", "2"));
        var tagged = FreeFunction(other, "join", Arg("head", "Swift.Int32"), Arg("tag", "Swift.Int32"), Arg("end", "Swift.Double", "2"));
        Assert.Equal(3, OverloadDefaultFloor.RequiredFloor(shorter, db));
        Assert.Equal([1], OverloadDefaultFloor.RecoverableArities(shorter, db).Order());
        Assert.Equal(3, OverloadDefaultFloor.RequiredFloor(tagged, db));
        Assert.Empty(OverloadDefaultFloor.RecoverableArities(tagged, db));
    }

    [Fact]
    public void OverlappingTails_ShorterAritySiblingTakesByConversion_StaysWithTheSibling()
    {
        // pick(_:b:c:d:) and pick(_:b:c:e:) share three positions, so both require all four. The
        // one-argument call is no other member's and comes back. The two-argument call is
        // pick(_:_:)'s: its (int, long) is not told apart from (long, int), since one pair of int
        // arguments converts to both, so a (long, int) trim would tie that call.
        var type = NewClass("Picker");
        type.Methods.Add(Method(type, "pick", Arg("a", "Swift.Int64"), Arg("b", "Swift.Int32", "0"),
            Arg("c", "Swift.Int32", "0"), Arg("d", "Swift.Bool", "false")));
        type.Methods.Add(Method(type, "pick", Arg("a", "Swift.Int64"), Arg("b", "Swift.Int32"),
            Arg("c", "Swift.Int32"), Arg("e", "Swift.Double", "0")));
        type.Methods.Add(Method(type, "pick", Arg("x", "Swift.Int32"), Arg("y", "Swift.Int64")));
        var emitted = EmitClass(type);

        AssertCallsBindParameters(emitted, "Picker", "Pick", null,
            ("t.Pick(1L)", "a"),
            ("t.Pick(1, 2)", "x,y"),
            ("t.Pick(1L, 2, 3, true)", "a,b,c,d"),
            ("t.Pick(1L, 2, 3, 4.0)", "a,b,c,e"));
    }

    [Fact]
    public void OverlappingTails_ShorterAritySiblingTakesByName_StaysWithTheSibling()
    {
        // pick(a:b:c:d:) and pick(a:b:c:e:) both require all four. A two-argument (int a, bool b)
        // trim would differ from pick(b:a:) position by position, but pick(a: 1, b: true) names its
        // arguments into both, so the two-argument call stays pick(b:a:)'s. The one-argument call
        // is no other member's and comes back.
        var type = NewClass("Picker");
        type.Methods.Add(Method(type, "pick", Arg("a", "Swift.Int32"), Arg("b", "Swift.Bool", "false"),
            Arg("c", "Swift.Int32", "0"), Arg("d", "Swift.Bool", "false")));
        type.Methods.Add(Method(type, "pick", Arg("a", "Swift.Int32"), Arg("b", "Swift.Bool"),
            Arg("c", "Swift.Int32"), Arg("e", "Swift.Double", "0")));
        type.Methods.Add(Method(type, "pick", Arg("b", "Swift.Bool"), Arg("a", "Swift.Int32")));
        var emitted = EmitClass(type);

        AssertCallsBindParameters(emitted, "Picker", "Pick", null,
            ("t.Pick(1)", "a"),
            ("t.Pick(a: 1, b: true)", "b,a"),
            ("t.Pick(true, 1)", "b,a"),
            ("t.Pick(1, true, 2, false)", "a,b,c,d"));
    }

    [Fact]
    public void OverlappingTails_ShorterAritySiblingTakesByNamePastThePrefix_StaysWithTheSibling()
    {
        // The async form of the shape above, beside pick(enabled:b:a:), which defaults everything.
        // Its `a` sits past the first two positions, yet pick(a: 1, b: true) and pick(a: 1) name
        // their arguments into it as well, so neither shorter call comes back to pick(a:b:c:d:).
        var type = NewClass("Picker");
        type.Methods.Add(Member(type, "pick", isConstructor: false, isAsync: true,
            [Arg("a", "Swift.Int32"), Arg("b", "Swift.Bool", "false"), Arg("c", "Swift.Int32", "0"), Arg("d", "Swift.Bool", "false")]));
        type.Methods.Add(Member(type, "pick", isConstructor: false, isAsync: true,
            [Arg("a", "Swift.Int32"), Arg("b", "Swift.Bool"), Arg("c", "Swift.Int32"), Arg("e", "Swift.Double", "0")]));
        type.Methods.Add(Member(type, "pick", isConstructor: false, isAsync: true,
            [Arg("enabled", "Swift.Bool", "true"), Arg("b", "Swift.Bool", "false"), Arg("a", "Swift.Int32", "0")]));
        var emitted = EmitClass(type);

        AssertCallsBindParameters(emitted, "Picker", "PickAsync", null,
            ("t.PickAsync(a: 1)", "enabled,b,a,cancellationToken"),
            ("t.PickAsync(a: 1, b: true)", "enabled,b,a,cancellationToken"),
            ("t.PickAsync(1, true, 2, false)", "a,b,c,d,cancellationToken"));
    }

    [Fact]
    public void NewerInitializer_YieldsItsDefaults_ToTheOlderLongerInitializer()
    {
        // RealityFoundation's DirectionalLightComponent.Shadow: init(maximumDistance:depthBias:) with
        // both parameters defaulted since iOS 13, and init(layers:) added in iOS 27 with its one
        // parameter defaulted. new Shadow() reaches both. The newer initializer gives up its default:
        // the older one keeps the defaults its callers, and the package's copy built with an SDK that
        // lacked init(layers:), already compiled in.
        var type = NewClass("Shadow");
        var older = Init(type, Arg("maximumDistance", "Swift.Float", "5.0"), Arg("depthBias", "Swift.Float", "1.0"));
        older.AvailabilityAnnotations = [Introduced("iOS", "13.0"), Introduced("macOS", "10.15")];
        var newer = Init(type, Arg("layers", "Swift.Optional<TestModule.Layers>", "nil"));
        newer.AvailabilityAnnotations = [Introduced("iOS", "27.0"), Introduced("macOS", "27.0")];
        type.Methods.Add(older);
        type.Methods.Add(newer);
        var db = CreateTypeDatabase([type], [("Layers", TypeRecordKind.Class)]);

        Assert.Equal(0, OverloadDefaultFloor.RequiredFloor(older, db));
        Assert.Equal(1, OverloadDefaultFloor.RequiredFloor(newer, db));
        Assert.Empty(OverloadDefaultFloor.RecoverableArities(newer, db));

        var emitted = EmitClass(type, ("Layers", TypeRecordKind.Class));
        var olderCtor = PublicMembers(emitted, "Shadow", "Shadow").Single(c => c.ParameterList.Parameters.Count == 2);
        Assert.Equal(["5.0f", "1.0f"], olderCtor.ParameterList.Parameters.Select(p => p.Default?.Value.ToString()));
        AssertCallsBindParameters(emitted, "Shadow", "Shadow", "namespace TestModule { public class Layers { } }",
            ("new Shadow()", "maximumDistance,depthBias"),
            ("new Shadow(2f)", "maximumDistance,depthBias"),
            ("new Shadow(2f, 0.5f)", "maximumDistance,depthBias"),
            ("new Shadow(new TestModule.Layers())", "layers"),
            ("new Shadow(layers: null)", "layers"));
    }

    [Fact]
    public void EqualAvailability_LongerInitializerStillYields()
    {
        // Negative control: the same pair introduced together. Availability does not order them, so
        // Swift's own choice still decides: the longer initializer's overlapping default goes.
        var type = NewClass("Shadow");
        var longer = Init(type, Arg("maximumDistance", "Swift.Float", "5.0"), Arg("depthBias", "Swift.Float", "1.0"));
        longer.AvailabilityAnnotations = [Introduced("iOS", "27.0")];
        var shorter = Init(type, Arg("layers", "Swift.Optional<TestModule.Layers>", "nil"));
        shorter.AvailabilityAnnotations = [Introduced("iOS", "27.0")];
        type.Methods.Add(longer);
        type.Methods.Add(shorter);
        var db = CreateTypeDatabase([type], [("Layers", TypeRecordKind.Class)]);

        Assert.Equal(1, OverloadDefaultFloor.RequiredFloor(longer, db));
        Assert.Equal(0, OverloadDefaultFloor.RequiredFloor(shorter, db));
    }

    [Fact]
    public void UnknownAvailability_LongerInitializerStillYields()
    {
        // Negative control: neither member declares availability (a library without @available).
        var type = NewClass("Shadow");
        var longer = Init(type, Arg("maximumDistance", "Swift.Float", "5.0"), Arg("depthBias", "Swift.Float", "1.0"));
        var shorter = Init(type, Arg("layers", "Swift.Optional<TestModule.Layers>", "nil"));
        type.Methods.Add(longer);
        type.Methods.Add(shorter);
        var db = CreateTypeDatabase([type], [("Layers", TypeRecordKind.Class)]);

        Assert.Equal(1, OverloadDefaultFloor.RequiredFloor(longer, db));
        Assert.Equal(0, OverloadDefaultFloor.RequiredFloor(shorter, db));
    }

    [Fact]
    public void NewerMethodOfEqualArity_YieldsAlone()
    {
        // blend(_:weight:) since iOS 13, blend(_:scale:) since iOS 27: Blend(1) fits both. Equal
        // arity would cost both their defaults; the newer one gives up its default alone, and the
        // short call stays with the older method.
        var type = NewClass("Mixer");
        var older = Method(type, "blend", Arg("a", "Swift.Int32"), Arg("weight", "Swift.Int32", "1"));
        older.AvailabilityAnnotations = [Introduced("iOS", "13.0")];
        var newer = Method(type, "blend", Arg("a", "Swift.Int32"), Arg("scale", "Swift.Double", "1.5"));
        newer.AvailabilityAnnotations = [Introduced("iOS", "27.0")];
        type.Methods.Add(older);
        type.Methods.Add(newer);
        var emitted = EmitClass(type);

        AssertCallsBindParameters(emitted, "Mixer", "Blend", null,
            ("t.Blend(1)", "a,weight"), ("t.Blend(1, 4)", "a,weight"), ("t.Blend(1, 2.5)", "a,scale"));
    }

    [Fact]
    public void ParameterlessInitializer_KeepsTheEmptyCall_AndTheNewerInitializerStillYields()
    {
        // The full Shadow shape: init() and init(maximumDistance:depthBias:) since iOS 13, init(layers:)
        // since iOS 27. new Shadow() fills every parameter of init(), so C# binds it there; the newer
        // initializer still gives up its default to the older defaulted one, which keeps both of its own.
        var type = NewClass("Shadow");
        var empty = Init(type);
        var distance = Init(type, Arg("maximumDistance", "Swift.Float", "5.0"), Arg("depthBias", "Swift.Float", "1.0"));
        var layers = Init(type, Arg("layers", "Swift.Optional<TestModule.Layers>", "nil"));
        empty.AvailabilityAnnotations = [Introduced("iOS", "13.0")];
        distance.AvailabilityAnnotations = [Introduced("iOS", "13.0")];
        layers.AvailabilityAnnotations = [Introduced("iOS", "27.0")];
        type.Methods.Add(empty);
        type.Methods.Add(distance);
        type.Methods.Add(layers);
        var db = CreateTypeDatabase([type], [("Layers", TypeRecordKind.Class)]);

        Assert.Equal(0, OverloadDefaultFloor.RequiredFloor(distance, db));
        Assert.Equal(1, OverloadDefaultFloor.RequiredFloor(layers, db));
        AssertCallsBindParameters(EmitClass(type, ("Layers", TypeRecordKind.Class)), "Shadow", "Shadow",
            "namespace TestModule { public class Layers { } }",
            ("new Shadow()", ""),
            ("new Shadow(2f)", "maximumDistance,depthBias"),
            ("new Shadow(depthBias: 0.5f)", "maximumDistance,depthBias"),
            ("new Shadow(layers: null)", "layers"));
    }

    [Fact]
    public void NewerMember_GivesUpEnough_ThatNoNamedCallBindsBoth()
    {
        // f(_:flag:shared:) since iOS 13, f(_:shared:count:) since iOS 27. Requiring shared in the newer
        // member clears every positional call, but F(1, shared: 2) would still fit both with a default
        // left over; the newer member requires count as well, so that call stays with the older one.
        var type = NewClass("Router");
        var older = Method(type, "route", Arg("a", "Swift.Int32"), Arg("flag", "Swift.Bool", "false"), Arg("shared", "Swift.Int32", "0"));
        older.AvailabilityAnnotations = [Introduced("iOS", "13.0")];
        var newer = Method(type, "route", Arg("a", "Swift.Int32"), Arg("shared", "Swift.Int32", "0"), Arg("count", "Swift.Int64", "0"));
        newer.AvailabilityAnnotations = [Introduced("iOS", "27.0")];
        type.Methods.Add(older);
        type.Methods.Add(newer);
        var db = CreateTypeDatabase(type);

        Assert.Equal(0, OverloadDefaultFloor.RequiredFloor(older, db));
        Assert.Equal(3, OverloadDefaultFloor.RequiredFloor(newer, db));
        AssertCallsBindParameters(EmitClass(type), "Router", "Route", null,
            ("t.Route(1)", "a,flag,shared"),
            ("t.Route(1, shared: 2)", "a,flag,shared"),
            ("t.Route(1, true)", "a,flag,shared"),
            ("t.Route(1, 2, 3L)", "a,shared,count"));
    }

    [Fact]
    public void Floors_DoNotDependOnDeclarationOrder()
    {
        // set(_:factor:count:) since iOS 13, set(_:mode:) since iOS 16, set(flag:) since iOS 17, declared
        // in every order. set(_:mode:) yields to the oldest and no longer reaches the empty call, so
        // the newest keeps it rather than giving it up to a member that no longer competes for it.
        foreach (var order in new[] { new[] { 0, 1, 2 }, new[] { 0, 2, 1 }, new[] { 1, 0, 2 }, new[] { 1, 2, 0 }, new[] { 2, 0, 1 }, new[] { 2, 1, 0 } })
        {
            var type = NewClass("Mode");
            var oldest = Method(type, "set", Arg("a", "Swift.Int32"), Arg("factor", "Swift.Double", "0"), Arg("count", "Swift.Int64", "0"));
            oldest.AvailabilityAnnotations = [Introduced("iOS", "13.0")];
            var middle = Method(type, "set", Arg("a", "Swift.Int32", "0"), Arg("mode", "Swift.Int32", "0"));
            middle.AvailabilityAnnotations = [Introduced("iOS", "16.0")];
            var newest = Method(type, "set", Arg("flag", "Swift.Bool", "false"));
            newest.AvailabilityAnnotations = [Introduced("iOS", "17.0")];
            var members = new[] { oldest, middle, newest };
            foreach (int k in order)
                type.Methods.Add(members[k]);
            var db = CreateTypeDatabase(type);

            Assert.Equal(0, OverloadDefaultFloor.RequiredFloor(oldest, db));
            Assert.Equal(2, OverloadDefaultFloor.RequiredFloor(middle, db));
            Assert.Equal(0, OverloadDefaultFloor.RequiredFloor(newest, db));
            AssertCallsBindParameters(EmitClass(type), "Mode", "Set", null,
                ("t.Set()", "flag"),
                ("t.Set(1)", "a,factor,count"),
                ("t.Set(1, 2)", "a,mode"),
                ("t.Set(true)", "flag"));
        }
    }

    [Fact]
    public void NewerMember_ThatCouldWinOneArgumentEach_LeavesThePairToTheArityRule()
    {
        // tune(_:shared:other:) since iOS 13 takes (Int32, Int64, Int32), tune(_:shared:other:) since
        // iOS 27 takes (Int32, Int32, Int64). Even with every parameter required, Tune(1, shared: 2,
        // other: 3) fits both and each converts one argument better, so requiring them would not
        // settle the pair: the arity rule decides it as before.
        var type = NewClass("Tuner");
        var older = Method(type, "tune", Arg("a", "Swift.Int32"), Arg("shared", "Swift.Int64", "0"), Arg("other", "Swift.Int32", "0"));
        older.AvailabilityAnnotations = [Introduced("iOS", "13.0")];
        var newer = Method(type, "tune", Arg("a", "Swift.Int32"), Arg("shared", "Swift.Int32", "0"), Arg("other", "Swift.Int64", "0"));
        newer.AvailabilityAnnotations = [Introduced("iOS", "27.0")];
        type.Methods.Add(older);
        type.Methods.Add(newer);
        var db = CreateTypeDatabase(type);

        Assert.Equal(2, OverloadDefaultFloor.RequiredFloor(older, db));
        Assert.Equal(2, OverloadDefaultFloor.RequiredFloor(newer, db));
    }

    [Fact]
    public void NewerAsyncMember_StillLeavesItsTokenToADefault_SoTheArityRuleDecides()
    {
        // fetch(_:flag:shared:) since iOS 13 and fetch(_:shared:) since iOS 27, both async. Requiring
        // every parameter of the newer one leaves its CancellationToken defaulted, so FetchAsync(1,
        // shared: 2) would need a default from each: the arity rule decides the pair as before.
        var type = NewClass("Fetcher");
        var older = Member(type, "fetch", isConstructor: false, isAsync: true,
            [Arg("a", "Swift.Int32"), Arg("flag", "Swift.Bool", "false"), Arg("shared", "Swift.Int32", "0")]);
        older.AvailabilityAnnotations = [Introduced("iOS", "13.0")];
        var newer = Member(type, "fetch", isConstructor: false, isAsync: true,
            [Arg("a", "Swift.Int32"), Arg("shared", "Swift.Int32", "0")]);
        newer.AvailabilityAnnotations = [Introduced("iOS", "27.0")];
        type.Methods.Add(older);
        type.Methods.Add(newer);
        var db = CreateTypeDatabase(type);

        Assert.Equal(2, OverloadDefaultFloor.RequiredFloor(older, db));
        Assert.Equal(0, OverloadDefaultFloor.RequiredFloor(newer, db));
        AssertCallsBindParameters(EmitClass(type), "Fetcher", "FetchAsync", null,
            ("t.FetchAsync(1, shared: 2)", "a,shared,cancellationToken"));
    }

    [Fact]
    public void NewerAsyncMember_DoesNotYield_IntoANamedTieWithASiblingOfItsOwnAge()
    {
        // fetch(guardFlag:) since iOS 13; fetch(_:flag:shared:) and fetch(_:shared:) since iOS 27, all
        // async. fetch(_:shared:) ties with the oldest on the empty call, but requiring its parameters
        // would leave FetchAsync(1, shared: 2) to its contemporary as well, each needing a default (the
        // token, and flag): it does not yield, and the arity rule settles the set.
        var type = NewClass("Fetcher");
        var oldest = Member(type, "fetch", isConstructor: false, isAsync: true, [Arg("guardFlag", "Swift.Bool", "false")]);
        oldest.AvailabilityAnnotations = [Introduced("iOS", "13.0")];
        var flagged = Member(type, "fetch", isConstructor: false, isAsync: true,
            [Arg("a", "Swift.Int32"), Arg("flag", "Swift.Bool", "false"), Arg("shared", "Swift.Int32", "0")]);
        flagged.AvailabilityAnnotations = [Introduced("iOS", "27.0")];
        var shared = Member(type, "fetch", isConstructor: false, isAsync: true,
            [Arg("a", "Swift.Int32", "0"), Arg("shared", "Swift.Int32", "0")]);
        shared.AvailabilityAnnotations = [Introduced("iOS", "27.0")];
        type.Methods.Add(oldest);
        type.Methods.Add(flagged);
        type.Methods.Add(shared);

        AssertCallsBindParameters(EmitClass(type), "Fetcher", "FetchAsync", null,
            ("t.FetchAsync()", "guardFlag,cancellationToken"),
            ("t.FetchAsync(1, shared: 2)", "a,shared,cancellationToken"));
    }

    [Fact]
    public void NewerMember_YieldsTheSameWay_InEveryDeclarationOrder()
    {
        // Two members introduced together and a third introduced later that ties with both. Every
        // declaration order gives each member the same floor, and the named call that reaches all
        // three binds the oldest-declared defaults rather than tying.
        var orders = new[] { new[] { 0, 1, 2 }, new[] { 1, 0, 2 }, new[] { 2, 1, 0 }, new[] { 0, 2, 1 }, new[] { 1, 2, 0 }, new[] { 2, 0, 1 } };
        string? expected = null;
        foreach (var order in orders)
        {
            var type = NewClass("Slots");
            var members = new[]
            {
                Method(type, "fill", Arg("a", "Swift.Int32"), Arg("flag", "Swift.Bool", "false"), Arg("shared", "Swift.Int32", "0"), Arg("other", "Swift.Int32", "0")),
                Method(type, "fill", Arg("a", "Swift.Int32"), Arg("slot", "Swift.Int32"), Arg("extra", "Swift.Double", "0"), Arg("pad", "Swift.Int32", "0"), Arg("reserve", "Swift.Int32", "0")),
                Method(type, "fill", Arg("a", "Swift.Int32"), Arg("shared", "Swift.Int32", "0"), Arg("other", "Swift.Int32", "0"), Arg("tail", "Swift.Int32", "0")),
            };
            members[0].AvailabilityAnnotations = [Introduced("iOS", "13.0")];
            members[1].AvailabilityAnnotations = [Introduced("iOS", "13.0")];
            members[2].AvailabilityAnnotations = [Introduced("iOS", "27.0")];
            foreach (int k in order)
                type.Methods.Add(members[k]);
            var db = CreateTypeDatabase(type);
            var floors = string.Join(",", members.Select(m => OverloadDefaultFloor.RequiredFloor(m, db)));
            Assert.Equal(expected ??= floors, floors);
            AssertCallsBindParameters(EmitClass(type), "Slots", "Fill", null,
                ("t.Fill(1, shared: 2, other: 3)", "a,flag,shared,other"));
        }
        Assert.Equal("0,0,4", expected);
    }

    [Theory]
    [InlineData(ApplePlatform.iOS, "iOS 13.0", "iOS 27.0", -1)]
    [InlineData(ApplePlatform.iOS, "iOS 27.0", "iOS 13.0", 1)]
    [InlineData(ApplePlatform.iOS, "iOS 27.0", "iOS 27.0", 0)]
    [InlineData(ApplePlatform.iOS, "", "iOS 27.0", -1)]
    [InlineData(ApplePlatform.iOS, "", "", 0)]
    // The target platform decides, not another platform's order.
    [InlineData(ApplePlatform.macOS, "iOS 13.0,macOS 27.0", "iOS 27.0,macOS 15.0", 1)]
    // Mac Catalyst takes the iOS floor when it is higher than its own.
    [InlineData(ApplePlatform.MacCatalyst, "iOS 13.0,macCatalyst 13.0", "iOS 27.0,macCatalyst 14.0", -1)]
    [InlineData(ApplePlatform.MacCatalyst, "iOS 13.0", "macCatalyst 27.0", -1)]
    // Neither names tvOS: available there from the start, whatever other platforms declare.
    [InlineData(ApplePlatform.tvOS, "iOS 13.0,macOS 10.15", "iOS 27.0,macOS 27.0", 0)]
    public void CompareIntroduced_OrdersByTheTargetPlatformFloor(ApplePlatform platform, string a, string b, int expected)
    {
        var type = NewClass("Holder");
        var first = Method(type, "first");
        first.AvailabilityAnnotations = Floors(a);
        var second = Method(type, "second");
        second.AvailabilityAnnotations = Floors(b);
        type.Methods.Add(first);
        type.Methods.Add(second);

        Assert.Equal(expected, OverloadDefaultFloor.CompareIntroduced(first, second, platform));
        Assert.Equal(-expected, OverloadDefaultFloor.CompareIntroduced(second, first, platform));

        static List<AvailabilityAnnotation> Floors(string spec) => spec.Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(f => f.Split(' ')).Select(f => Introduced(f[0], f[1])).ToList();
    }

    [Fact]
    public void CompareIntroduced_ReadsTheEnclosingTypeAndIgnoresRuntimeAndInferredFloors()
    {
        // A member without its own floor takes its type's. A floor the binding only needs at runtime
        // (a parameterized existential's metadata) is no introduction, nor is one the OS symbol
        // inventory inferred, which can name the generating SDK rather than the member's release.
        var type = NewClass("Holder");
        type.AvailabilityAnnotations = [Introduced("iOS", "15.0")];
        var inherited = Method(type, "inherited");
        var runtimeOnly = Method(type, "runtimeOnly");
        runtimeOnly.AvailabilityAnnotations = [Introduced("iOS", "16.0") with { IsRuntimeSupportFloor = true }];
        var inferred = Method(type, "inferred");
        inferred.AvailabilityAnnotations = [Introduced("iOS", "16.0") with { IsRuntimeSupportFloor = true, IsInferredOsFloor = true }];

        Assert.Equal(0, OverloadDefaultFloor.CompareIntroduced(inherited, runtimeOnly, ApplePlatform.iOS));
        Assert.Equal(0, OverloadDefaultFloor.CompareIntroduced(inherited, inferred, ApplePlatform.iOS));
    }

    private static AvailabilityAnnotation Introduced(string platform, string version)
        => new(platform, version, null, null, false, false, null, null);

    #region Compile probe

    /// <summary>
    /// <see cref="AssertCallsBind"/>, identifying the bound member by its parameter names
    /// (comma-separated), which tell apart members of the same arity.
    /// </summary>
    private static void AssertCallsBindParameters(string emittedCSharp, string typeName, string memberName,
        string? supportSource, params (string Call, string Parameters)[] calls)
    {
        var (compilation, trees, errors) = CompileProbe(emittedCSharp, typeName, memberName, calls.Select(c => c.Call).ToArray(), supportSource);
        Assert.True(errors.Length == 0, string.Join(Environment.NewLine, errors.Select(e => e.ToString())));

        for (int i = 0; i < calls.Length; i++)
        {
            var call = trees[i].GetRoot().DescendantNodes().OfType<ExpressionSyntax>()
                .First(e => e is InvocationExpressionSyntax or ObjectCreationExpressionSyntax);
            var bound = compilation.GetSemanticModel(trees[i]).GetSymbolInfo(call).Symbol as IMethodSymbol;
            var names = bound == null ? "<none>" : string.Join(",", bound.Parameters.Select(p => p.Name));
            Assert.True(names == calls[i].Parameters,
                $"{calls[i].Call} should bind the ({calls[i].Parameters}) member, bound {bound?.ToDisplayString() ?? "<none>"}.");
        }
    }

    /// <summary>
    /// Compiles each call against stubs carrying the emitted members' own parameter lists (types,
    /// defaults, modifiers) and asserts it compiles and binds the member with the expected parameter
    /// count. The stubs stand in for the generated bodies, which need the runtime to compile.
    /// </summary>
    private static void AssertCallsBind(string emittedCSharp, string typeName, string memberName,
        params (string Call, int Parameters)[] calls)
    {
        var (compilation, trees, errors) = CompileProbe(emittedCSharp, typeName, memberName, calls.Select(c => c.Call).ToArray());
        Assert.True(errors.Length == 0, string.Join(Environment.NewLine, errors.Select(e => e.ToString())));

        for (int i = 0; i < calls.Length; i++)
        {
            var call = trees[i].GetRoot().DescendantNodes().OfType<ExpressionSyntax>()
                .First(e => e is InvocationExpressionSyntax or ObjectCreationExpressionSyntax);
            var bound = compilation.GetSemanticModel(trees[i]).GetSymbolInfo(call).Symbol as IMethodSymbol;
            Assert.True(bound?.Parameters.Length == calls[i].Parameters,
                $"{calls[i].Call} should bind the {calls[i].Parameters}-parameter member, bound {bound?.ToDisplayString() ?? "<none>"}.");
        }
    }

    private static (CSharpCompilation Compilation, List<SyntaxTree> CallTrees, Diagnostic[] Errors) CompileProbe(
        string emittedCSharp, string typeName, string memberName, string[] calls, string? supportSource = null)
    {
        var members = PublicMembers(emittedCSharp, typeName, memberName).ToList();
        Assert.NotEmpty(members);

        var stubs = string.Join(Environment.NewLine, members.Select(m => m switch
        {
            ConstructorDeclarationSyntax => $"    public {typeName}{m.ParameterList} {{ }}",
            MethodDeclarationSyntax method => $"    {(method.Modifiers.Any(SyntaxKind.StaticKeyword) ? "public static" : "public")} object {memberName}{m.ParameterList} => null!;",
            _ => throw new InvalidOperationException(m.Kind().ToString()),
        }));
        var declaration = CSharpSyntaxTree.ParseText($$"""
            public class {{typeName}}
            {
            {{stubs}}
            }
            """, path: typeName + ".cs");
        var callTrees = calls.Select((call, i) => CSharpSyntaxTree.ParseText($$"""
            public static class Consumer{{i}}
            {
                public static object Call({{typeName}} t) => {{call}};
            }
            """, path: $"call{i}.cs")).ToList();
        if (supportSource != null)
            callTrees.Add(CSharpSyntaxTree.ParseText(supportSource, path: "support.cs"));

        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator).Select(p => MetadataReference.CreateFromFile(p));
        var compilation = CSharpCompilation.Create("OverloadProbe" + Guid.NewGuid().ToString("N"),
            callTrees.Prepend(declaration), references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
        var errors = compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();
        return (compilation, callTrees, errors);
    }

    private static IEnumerable<BaseMethodDeclarationSyntax> PublicMembers(string emittedCSharp, string typeName, string memberName)
        => CSharpSyntaxTree.ParseText(emittedCSharp).GetRoot().DescendantNodes()
            .OfType<BaseMethodDeclarationSyntax>()
            .Where(m => m.Modifiers.Any(SyntaxKind.PublicKeyword))
            .Where(m => m switch
            {
                ConstructorDeclarationSyntax ctor => memberName == typeName && ctor.Identifier.Text == typeName,
                MethodDeclarationSyntax method => method.Identifier.Text == memberName,
                _ => false,
            });

    #endregion

    #region Emission helpers

    private static int _mangleCounter;

    internal static ClassDecl NewClass(string name)
    {
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var classDecl = new ClassDecl
        {
            Name = name,
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"TestModule.{name}"),
            MangledName = $"$s10TestModule{name.Length}{name}CN",
            IsFinal = true,
            Properties = new List<PropertyDecl>(),
            Methods = new List<MethodDecl>(),
            Types = new List<TypeDecl>(),
            Operators = new List<OperatorDecl>(),
            Subscripts = new List<SubscriptDecl>(),
            GenericParameters = new List<GenericArgumentDecl>(),
            Conformances = new List<TypeConformance>(),
            ParentDecl = moduleDecl,
            ModuleDecl = moduleDecl,
        };
        moduleDecl.Types.Add(classDecl);
        return classDecl;
    }

    internal static ArgumentDecl Arg(string name, string swiftType, string? defaultExpression = null) => new()
    {
        Name = name,
        PrivateName = name,
        SwiftTypeSpec = TypeSpecParser.Parse(swiftType)!,
        HasDefaultArg = defaultExpression != null,
        SwiftDefaultExpression = defaultExpression,
        IsInOut = false,
        IsGeneric = false,
        ParentDecl = null,
        ModuleDecl = null,
    };

    internal static MethodDecl Method(ClassDecl parent, string name, params ArgumentDecl[] args)
        => Method(parent, name, isAsync: false, args);

    internal static MethodDecl Method(ClassDecl parent, string name, bool isAsync, params ArgumentDecl[] args)
        => Member(parent, name, isConstructor: false, isAsync, args);

    internal static MethodDecl Init(ClassDecl parent, params ArgumentDecl[] args)
        => Member(parent, "init", isConstructor: true, isAsync: false, args);

    private static MethodDecl FreeFunction(ModuleDecl module, string name, params ArgumentDecl[] args)
    {
        var labels = string.Concat(args.Select(a => $"{a.Name.Length}{a.Name}"));
        var signature = new List<ArgumentDecl>
        {
            new()
            {
                Name = "",
                PrivateName = "",
                SwiftTypeSpec = new NamedTypeSpec("Swift.Int32"),
                IsInOut = false,
                IsGeneric = false,
                ParentDecl = null,
                ModuleDecl = module,
            },
        };
        signature.AddRange(args);
        var function = new MethodDecl
        {
            Name = name,
            MangledName = $"$s10TestModule{name.Length}{name}{labels}_{Interlocked.Increment(ref _mangleCounter)}F",
            MethodType = MethodType.Static,
            IsConstructor = false,
            CSSignature = signature,
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = module,
            ModuleDecl = module,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false,
        };
        module.Methods.Add(function);
        return function;
    }

    private static MethodDecl Member(ClassDecl parent, string name, bool isConstructor, bool isAsync, ArgumentDecl[] args)
        => Member(parent, name, isConstructor, isAsync, isStatic: isConstructor, args);

    private static MethodDecl Member(ClassDecl parent, string name, bool isConstructor, bool isAsync, bool isStatic, ArgumentDecl[] args)
    {
        var returnArg = new ArgumentDecl
        {
            Name = "",
            PrivateName = "",
            SwiftTypeSpec = isConstructor
                ? new NamedTypeSpec(parent.SwiftTypeName.ToString())
                : new NamedTypeSpec("Swift.Int32"),
            IsInOut = false,
            IsGeneric = false,
            ParentDecl = null,
            ModuleDecl = parent.ModuleDecl,
        };
        var labels = string.Concat(args.Select(a => $"{a.Name.Length}{a.Name}"));
        var signature = new List<ArgumentDecl> { returnArg };
        signature.AddRange(args);
        return new MethodDecl
        {
            Name = name,
            MangledName = $"$s10TestModule{parent.Name.Length}{parent.Name}C{name.Length}{name}{labels}_{Interlocked.Increment(ref _mangleCounter)}F",
            MethodType = isStatic ? MethodType.Static : MethodType.Instance,
            IsConstructor = isConstructor,
            CSSignature = signature,
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = parent,
            ModuleDecl = parent.ModuleDecl,
            Throws = false,
            IsAsync = isAsync,
            IsSynthesizedAccessor = false,
        };
    }

    internal static TypeDatabase CreateTypeDatabase(params ClassDecl[] classes)
        => CreateTypeDatabase(classes, []);

    internal static TypeDatabase CreateTypeDatabase(ClassDecl[] classes, (string Name, TypeRecordKind Kind)[] namedTypes)
    {
        var db = new TypeDatabase();
        var swiftModule = new ModuleTypeDatabase("Swift", "/usr/lib/swift/libswiftCore.dylib");
        foreach (var (swiftName, ns, csName, accessor) in new[]
                 {
                     ("Swift.Int32", "System", "Int32", "$ss5Int32VMa"),
                     ("Swift.Double", "System", "Double", "$sSdMa"),
                     ("Swift.Int64", "System", "Int64", "$ss5Int64VMa"),
                     ("Swift.Bool", "System", "Boolean", "$sSbMa"),
                     ("Swift.Float", "System", "Single", "$sSfMa"),
                 })
        {
            swiftModule.RegisterType(
                SwiftTypeName.FromModuleQualifiedName(swiftName),
                new TypeRecord
                {
                    CSharpTypeName = CSharpTypeName.FromNamespaceAndName(ns, csName),
                    SwiftTypeName = SwiftTypeName.FromModuleQualifiedName(swiftName),
                    MetadataAccessor = accessor,
                    Flags = TypeRecordFlags.Frozen,
                    Kind = TypeRecordKind.Struct,
                });
        }
        swiftModule.RegisterType(SwiftTypeName.FromModuleQualifiedName("Swift.String"), new TypeRecord
        {
            CSharpTypeName = CSharpTypeName.FromNamespaceAndName("Swift", "SwiftString"),
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Swift.String"),
            MetadataAccessor = "$sSSMa",
            Flags = TypeRecordFlags.Frozen | TypeRecordFlags.RequiresMemoryManagement,
            Kind = TypeRecordKind.Struct,
        });
        swiftModule.RegisterType(SwiftTypeName.FromModuleQualifiedName("Swift.Array"), new TypeRecord
        {
            CSharpTypeName = CSharpTypeName.FromNamespaceAndName("Swift", "SwiftArray"),
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Swift.Array"),
            MetadataAccessor = "$sSaMa",
            Flags = TypeRecordFlags.Frozen | TypeRecordFlags.RequiresMemoryManagement,
            Kind = TypeRecordKind.Struct,
        });
        db.AddModuleDatabase(swiftModule);

        var testModule = new ModuleTypeDatabase("TestModule", "/tmp/TestModule.dylib");
        foreach (var classDecl in classes)
        {
            testModule.RegisterType(
                classDecl.SwiftTypeName,
                new TypeRecord
                {
                    CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", classDecl.Name),
                    SwiftTypeName = classDecl.SwiftTypeName,
                    MetadataAccessor = $"{classDecl.MangledName}Ma",
                    Kind = TypeRecordKind.Class,
                    Flags = TypeRecordFlags.None,
                });
        }
        foreach (var (name, kind) in namedTypes)
        {
            testModule.RegisterType(
                SwiftTypeName.FromModuleQualifiedName($"TestModule.{name}"),
                new TypeRecord
                {
                    CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", name),
                    SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"TestModule.{name}"),
                    MetadataAccessor = $"$s10TestModule{name.Length}{name}Ma",
                    Kind = kind,
                    Flags = TypeRecordFlags.None,
                    SuperclassTypeName = name == "SubModel" ? SwiftTypeName.FromModuleQualifiedName("TestModule.Model") : null,
                });
        }
        db.AddModuleDatabase(testModule);
        return db;
    }

    internal static string EmitClass(ClassDecl classDecl, params (string Name, TypeRecordKind Kind)[] namedTypes)
        => EmitClassWithSwift(classDecl, namedTypes).CSharp;

    internal static (string CSharp, string Swift) EmitClassWithSwift(ClassDecl classDecl, params (string Name, TypeRecordKind Kind)[] namedTypes)
    {
        var db = CreateTypeDatabase([classDecl], namedTypes);
        var csOutput = new StringWriter();
        var swiftOutput = new StringWriter();
        var handler = new ClassHandler(NullLogger<ClassHandler>.Instance);
        var env = handler.Marshal(classDecl, db);
        handler.Emit(new CSharpWriter(csOutput), new SwiftWriter(swiftOutput), env,
            new Conductor(NullLoggerFactory.Instance), TypeHandlerContext.Empty);
        return (csOutput.ToString(), swiftOutput.ToString());
    }

    #endregion
}
