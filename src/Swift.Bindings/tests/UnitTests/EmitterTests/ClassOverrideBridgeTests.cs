// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using System.Text.RegularExpressions;
using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// C# override dispatch for open Swift classes: which classes and members take part, how the
/// forward call and constructor are rewritten, and what the module emits for them (the Swift bridge
/// subclass and the C# receivers). The BindingTests <c>ClassOverrideDispatchTests</c> run the result.
/// </summary>
public class ClassOverrideBridgeTests
{
    // ==================== Eligibility ====================

    [Fact]
    public void OpenScalarMethodOfOpenClass_IsOverridable()
    {
        var (module, _) = CreateEnvironment();
        var host = CreateClass("Host", module);
        var transform = AddMethod(host, "transform", "Swift.Int32", ("_", "x", "Swift.Int32"));

        Assert.True(ClassOverrideBridge.IsBridgeEligible(host));
        Assert.True(ClassOverrideBridge.IsSwiftOverridable(transform));
    }

    [Theory]
    [InlineData("notOpen")]
    [InlineData("final")]
    [InlineData("async")]
    [InlineData("throws")]
    [InlineData("stringParameter")]
    [InlineData("stringResult")]
    [InlineData("inout")]
    [InlineData("static")]
    [InlineData("disfavored")]
    [InlineData("debugParameterStripped")]
    [InlineData("defaultArgument")]
    public void MemberOutsideTheV1Shape_StaysForwardOnly(string shape)
    {
        var (module, _) = CreateEnvironment();
        var host = CreateClass("Host", module);
        var method = AddMethod(host, "transform",
            shape == "stringResult" ? "Swift.String" : "Swift.Int32",
            ("_", "x", shape == "stringParameter" ? "Swift.String" : "Swift.Int32"));
        switch (shape)
        {
            case "notOpen": method.IsOpen = false; break;
            case "final": method.IsFinal = true; break;
            case "async": method.IsAsync = true; break;
            case "throws": method.Throws = true; break;
            case "inout": method.CSSignature[1].IsInOut = true; break;
            case "static": method.MethodType = MethodType.Static; break;
            // super.transform(…) could pick a favored sibling.
            case "disfavored": method.IsDisfavoredOverload = true; break;
            // Swift declares a `line: UInt = #line` the projected signature dropped.
            case "debugParameterStripped":
                method.SignatureBeforeDebugStrip = method.CSSignature.ToList();
                break;
            // Its shorter C# overload reaches Swift's member through dynamic dispatch.
            case "defaultArgument": method.CSSignature[1].HasDefaultArg = true; break;
        }

        Assert.False(ClassOverrideBridge.IsSwiftOverridable(method));
    }

    [Fact]
    public void ClassReferenceParameterAndResult_AreOverridable_OnlyForABoundPureSwiftClassOfTheModule()
    {
        var (module, typeDb) = CreateEnvironment();
        var host = CreateClass("Host", module);
        var objc = CreateClass("Legacy", module);
        objc.IsObjCRooted = true;
        var unbound = CreateClass("Unbound", module);
        foreach (var c in new[] { host, objc, unbound })
            module.Types.Add(c);
        RegisterClass(typeDb, host);
        RegisterClass(typeDb, objc);

        var pair = AddMethod(host, "pair", "Swift.Int32", ("with", "other", "TestModule.Host"));
        var make = AddMethod(host, "make", "TestModule.Host", ("seed", "seed", "Swift.Int32"));
        var legacy = AddMethod(host, "legacy", "Swift.Int32", ("_", "other", "TestModule.Legacy"));
        var unboundArg = AddMethod(host, "unbound", "Swift.Int32", ("_", "other", "TestModule.Unbound"));
        var optional = AddMethod(host, "maybe", "Swift.Int32", ("_", "other", "Swift.Optional"));
        ((NamedTypeSpec)optional.CSSignature[1].SwiftTypeSpec).GenericParameters.Add(new NamedTypeSpec("TestModule.Host"));

        Assert.True(ClassOverrideBridge.IsSwiftOverridable(pair, typeDb));
        Assert.True(ClassOverrideBridge.IsSwiftOverridable(make, typeDb));
        // Without the type database only scalar slots are recognised.
        Assert.False(ClassOverrideBridge.IsSwiftOverridable(pair));
        Assert.False(ClassOverrideBridge.IsSwiftOverridable(legacy, typeDb));
        Assert.False(ClassOverrideBridge.IsSwiftOverridable(unboundArg, typeDb));
        Assert.False(ClassOverrideBridge.IsSwiftOverridable(optional, typeDb));
    }

    [Theory]
    [InlineData("open", true)]
    [InlineData("notOpen", false)]
    [InlineData("final", false)]
    [InlineData("static", false)]
    [InlineData("weak", false)]
    [InlineData("stringValue", false)]
    [InlineData("setterAvailability", false)]
    public void PropertyAccessor_IsOverridable_OnlyForAnOpenInstanceProperty(string shape, bool expected)
    {
        var (module, _) = CreateEnvironment();
        var host = CreateClass("Host", module);
        var property = AddProperty(host, "level", shape == "stringValue" ? "Swift.String" : "Swift.Int32", settable: true);
        switch (shape)
        {
            case "notOpen": property.IsOpen = false; break;
            case "final": property.IsFinal = true; break;
            case "static": property.IsStatic = true; break;
            case "weak": property.ReferenceOwnership = SwiftReferenceOwnership.Weak; break;
            case "setterAvailability": property.SetterAvailabilityAnnotations = new List<AvailabilityAnnotation> { default! }; break;
        }

        Assert.Equal(expected, ClassOverrideBridge.IsSwiftOverridable(property.Accessors[0].Method));
        Assert.Equal(expected, ClassOverrideBridge.IsSwiftOverridable(property.Accessors[1].Method));
    }

    [Theory]
    [InlineData("notOpen")]
    [InlineData("final")]
    [InlineData("objc")]
    [InlineData("nested")]
    [InlineData("actor")]
    [InlineData("superInAnotherModule")]
    public void ClassOutsideTheV1Shape_GetsNoBridge(string shape)
    {
        var (module, _) = CreateEnvironment();
        var host = CreateClass("Host", module);
        switch (shape)
        {
            case "notOpen": host.IsOpen = false; break;
            case "final": host.IsFinal = true; break;
            case "objc": host.IsObjCRooted = true; break;
            case "nested": host.ParentDecl = CreateClass("Outer", module); break;
            case "actor": host.IsActor = true; break;
            case "superInAnotherModule":
                var other = new ModuleDecl
                {
                    Name = "OtherModule",
                    Properties = new List<PropertyDecl>(),
                    Methods = new List<MethodDecl>(),
                    Types = new List<TypeDecl>(),
                    Dependencies = new List<string>(),
                    Protocols = new List<ProtocolDecl>(),
                    ParentDecl = null,
                    ModuleDecl = null,
                };
                var foreignBase = CreateClass("ForeignBase", other);
                host.ResolvedSuperclass = foreignBase;
                host.SuperclassUsr = "s:11OtherModule11ForeignBaseC";
                break;
        }

        Assert.False(ClassOverrideBridge.IsBridgeEligible(host));
    }

    [Fact]
    public void SubclassOfAnEligibleClass_IsEligible_AndAnUnresolvedSuperclassIsNot()
    {
        var (module, _) = CreateEnvironment();
        var root = CreateClass("Root", module);
        var derived = CreateClass("Derived", module, root);
        var orphan = CreateClass("Orphan", module);
        orphan.SuperclassUsr = "s:7Elsewhere4BaseC";

        Assert.True(ClassOverrideBridge.IsBridgeEligible(derived));
        Assert.False(ClassOverrideBridge.IsBridgeEligible(orphan));
    }

    [Fact]
    public void Constructor_DesignatedScalar_AllocatesTheBridge_ButFailableOrUninheritableDoesNot()
    {
        var (module, _) = CreateEnvironment();
        var host = CreateClass("Host", module);
        var designated = AddInit(host, ("seed", "seed", "Swift.Int32"));
        var failable = AddInit(host, ("other", "other", "Swift.Int32"));
        failable.IsFailable = true;
        var convenience = AddInit(host, ("label", "label", "Swift.Int32"));
        convenience.InitializerKind = SwiftInitializerKind.Convenience;
        // Its shorter C# overload would allocate the class itself.
        var defaulted = AddInit(host, ("rate", "rate", "Swift.Int32"), ("scale", "scale", "Swift.Int32"));
        defaulted.CSSignature[1].HasDefaultArg = true;

        Assert.True(ClassOverrideBridge.IsBridgeConstructor(designated, host));
        Assert.False(ClassOverrideBridge.IsBridgeConstructor(failable, host));
        Assert.False(ClassOverrideBridge.IsBridgeConstructor(defaulted, host));
        // A convenience initializer is inherited only when no designated initializer is hidden.
        Assert.True(ClassOverrideBridge.IsBridgeConstructor(convenience, host));
        host.HasMissingDesignatedInitializers = true;
        Assert.False(ClassOverrideBridge.IsBridgeConstructor(convenience, host));
    }

    // ==================== Call rewriting ====================

    [Fact]
    public void TrySplitCall_SplitsTopLevelArguments_AndKeepsNestedCommas()
    {
        Assert.True(ClassOverrideBridge.TrySplitCall(
            "var result = PInvoke_mix_1234ABCD(a, Pack(b, c), x ? 1 : 0, _handle.DangerousGetHandle());",
            out var prefix, out var callee, out var args, out var suffix));

        Assert.Equal("var result = ", prefix);
        Assert.Equal("PInvoke_mix_1234ABCD", callee);
        Assert.Equal(new[] { "a", "Pack(b, c)", "x ? 1 : 0", "_handle.DangerousGetHandle()" }, args);
        Assert.Equal(";", suffix);
    }

    [Theory]
    [InlineData("var result = PInvoke_x(\"a,b\", _handle.DangerousGetHandle());")]
    [InlineData("var result = Other(a);")]
    [InlineData("var result = MyPInvoke_x(a);")]
    public void TrySplitCall_RefusesShapesItCannotSplitSafely(string statement)
    {
        Assert.False(ClassOverrideBridge.TrySplitCall(statement, out _, out _, out _, out _));
    }

    // ==================== Module emission ====================

    [Fact]
    public void TryRewriteCall_RewritesTheMembersOwnForwardCall_ButNotADefaultArgumentCopyOfIt()
    {
        var (module, typeDb) = CreateEnvironment();
        var host = CreateClass("Host", module);
        RegisterClass(typeDb, host);
        var transform = AddMethod(host, "transform", "Swift.Int32", ("_", "x", "Swift.Int32"), ("_", "y", "Swift.Int32"));
        transform.UsesCdeclMethodWrapper = true;
        // A default-argument overload is a copy of the member the class does not declare: its
        // forward call has its own arity and no hook, so the bridge's super export cannot serve it.
        var copy = transform with { CSSignature = transform.CSSignature.Take(2).ToList() };
        const string Call = "var result = PInvoke_transform_1234ABCD(x, y, _handle.DangerousGetHandle());";
        const string CopyCall = "var result = PInvoke_transform_5678ABCD(x, _handle.DangerousGetHandle());";
        var context = new ModuleEmissionContext();

        Assert.True(ClassOverrideBridge.TryRewriteCall(new MethodEnvironment(transform, typeDb), Call, context, false, out var lines));
        Assert.Contains("_handle.IsOverrideBridged ?", string.Join("\n", lines));
        Assert.False(ClassOverrideBridge.TryRewriteCall(new MethodEnvironment(copy, typeDb), CopyCall, context, false, out _));
    }

    [Fact]
    public void Module_EmitsABridgeOverridingEachHookedSlot_ThatRunsSuperWhenInactive()
    {
        var (module, typeDb) = CreateEnvironment();
        var host = CreateClass("Host", module);
        RegisterClass(typeDb, host);
        var transform = AddMethod(host, "transform", "Swift.Int32", ("_", "x", "Swift.Int32"));
        var adjust = AddMethod(host, "adjust", "Swift.Int64", ("by", "amount", "Swift.Int64"), ("_", "flag", "Swift.Bool"));
        var init = AddInit(host, ("seed", "seed", "Swift.Int32"));

        var (cs, swift) = Emit(module, typeDb, Hook(host, init), Hook(host, transform, "Transform"), Hook(host, adjust, "Adjust"));

        Assert.Matches(@"final class __SBOverride_Host_\w+: TestModule\.Host, __SBOverrideBridge_TestModule", swift);
        Assert.Contains("override func transform(_ p0: Swift.Int32) -> Swift.Int32", swift);
        Assert.Contains("override func adjust(by p0: Swift.Int64, _ p1: Swift.Bool) -> Swift.Int64", swift);
        Assert.Contains("return super.transform(p0)", swift);
        Assert.Contains("return super.adjust(by: p0, p1)", swift);
        // The super requirement is the bridge's own function: unlabeled, so the export's
        // positional call matches whatever labels the Swift member has.
        Assert.Matches(@"func __sbSuper_Host_\w+_\w+\(_ p0: Swift\.Int64, _ p1: Swift\.Bool\) -> Swift\.Int64\n", swift);
        Assert.Matches(@"\.__sbSuper_Host_\w+_\w+\(p0, p1\)", swift);
        // Inactive (id 0) or unoverridden (mask bit clear) falls through to super.
        Assert.Contains("if __state.id != 0, __state.mask & (1 << 0) != 0", swift);
        Assert.Contains("if __state.id != 0, __state.mask & (1 << 1) != 0", swift);
        // C# sets the state while Swift threads read it: both sides take the instance's lock.
        Assert.Contains("let __state = __sbOverrideState()", swift);
        Assert.Contains("os_unfair_lock_lock(lock)", swift);
        // The lock lives in a stored object, which Swift destroys after every superclass deinit
        // has run: a hook that a superclass deinit reaches still finds it.
        Assert.Matches(@"private let __sbOverrideBox = __SBOverrideState_TestModule\(\)", swift);
        // Its own deinitializer, which runs before every superclass deinitializer, only ends
        // dispatch: no C# object is left to call by then, even when finalization released it.
        var bridgeDeinit = Regex.Matches(Regex.Match(swift, @"final class __SBOverride_[\s\S]*?\n}\n").Value, @"deinit \{[^\n]*\}");
        Assert.Equal("deinit { __sbOverrideBox.set(0, 0) }", Assert.Single(bridgeDeinit).Value);
        Assert.Contains(".__sbOverrideSetState(id, mask)", swift);
        Assert.Contains(".__sbOverrideSetState(0, 0)", swift);
        // The bridge declares no initializer of its own, so it inherits Host's.
        Assert.DoesNotContain("init(", Regex.Match(swift, @"final class __SBOverride_[\s\S]*?\n}\n").Value);
        Assert.Matches(@"Swift\.Unmanaged\.passRetained\(__SBOverride_Host_\w+\(seed: p0\)\)\.toOpaque\(\)", swift);

        // C# side: overrides found by reflection over public methods, one receiver per slot.
        // The class names the overrides Swift reaches, in the spelling SB1004 compares.
        Assert.Contains(
            "DynamicallyAccessedMemberTypes.PublicMethods)]\n" +
            "[global::Swift.Runtime.SwiftDispatchedOverrides(\"TestModule.Host.Transform(System.Int32)\", \"TestModule.Host.Adjust(System.Int64,System.Boolean)\", \".ctor(System.Int32)\")]\n" +
            "partial class Host",
            cs.Replace("\r", ""));
        Assert.Equal(2, Regex.Matches(cs, @"\[global::System\.Runtime\.InteropServices\.UnmanagedCallersOnly\(CallConvs = new\[\] \{ typeof\(global::System\.Runtime\.CompilerServices\.CallConvCdecl\) \}\)\]").Count);
        Assert.Contains("IsOverridden(actual, typeof(Host), typeof(global::TestModule.Host), \"Transform\", new global::System.Type[] { typeof(int) })", cs);
        Assert.Contains("IsOverridden(actual, typeof(Host), typeof(global::TestModule.Host), \"Adjust\", new global::System.Type[] { typeof(long), typeof(bool) })", cs);
        // A Bool crosses the C boundary as one byte.
        Assert.Contains("__SBOverrideReceive_1(global::System.IntPtr self, long id, long p0, byte p1, long* result)", cs);
        Assert.Contains("((global::TestModule.Host)peer).Adjust(p0, p1 != 0)", cs);
    }

    [Fact]
    public void Module_ClassReferenceSlots_LendArgumentsAndHandResultsBackOwned()
    {
        var (module, typeDb) = CreateEnvironment();
        var host = CreateClass("Host", module);
        module.Types.Add(host);
        RegisterClass(typeDb, host);
        var pair = AddMethod(host, "pair", "Swift.Int32", ("with", "other", "TestModule.Host"));
        var make = AddMethod(host, "make", "TestModule.Host", ("seed", "seed", "Swift.Int32"));
        var init = AddInit(host);

        var (cs, swift) = Emit(module, typeDb, Hook(host, init), Hook(host, pair, "Pair"), Hook(host, make, "Make"));

        Assert.Contains("override func pair(with p0: TestModule.Host) -> Swift.Int32", swift);
        Assert.Contains("override func make(seed p0: Swift.Int32) -> TestModule.Host", swift);
        // The slot lends its argument for the call, and adopts the receiver's +1 result.
        Assert.Contains("Swift.Unmanaged.passUnretained(p0).toOpaque()", swift);
        Assert.Contains("Swift.UnsafeMutablePointer<Swift.UnsafeMutableRawPointer?>", swift);
        Assert.Contains("Swift.Unmanaged<TestModule.Host>.fromOpaque(__o).takeRetainedValue()", swift);
        // Swift's implementation, called from C#: borrows the argument, returns +1 like the forward call.
        Assert.Contains("Swift.Unmanaged<TestModule.Host>.fromOpaque(p0).takeUnretainedValue()", swift);
        Assert.Matches(@"-> Swift\.UnsafeMutableRawPointer \{\s*Swift\.Unmanaged\.passRetained\(", swift);

        // The C# override gets an object holding its own reference, and returns one Swift owns.
        Assert.Contains("MarshalFromSwiftObject<global::TestModule.Host>(global::Swift.Runtime.Arc.Retain(p0))", cs);
        // The result's handle stays open while Swift's reference is taken.
        Assert.Matches(@"__h\.DangerousAddRef\(ref __added\);\s*\*result = global::Swift\.Runtime\.Arc\.Retain\(__h\.DangerousGetHandle\(\)\);", cs);
        // A class argument of Swift's implementation goes as the object's handle, like the forward call's.
        Assert.Matches(@"__SBOverrideSuper_\w+\(global::System\.Runtime\.InteropServices\.SafeHandle p0, global::System\.IntPtr self\)", cs);
        Assert.Contains("typeof(global::TestModule.Host)", cs);
        Assert.Contains("\"TestModule.Host.Pair(TestModule.Host)\"", cs);
        Assert.Contains("private static partial global::System.IntPtr __SBOverrideSuper_", cs);
    }

    [Fact]
    public void Module_PropertyAccessors_OverrideTheSwiftPropertyAsAWhole()
    {
        var (module, typeDb) = CreateEnvironment();
        var host = CreateClass("Host", module);
        RegisterClass(typeDb, host);
        var level = AddProperty(host, "level", "Swift.Int32", settable: true);
        var ceiling = AddProperty(host, "ceiling", "Swift.Int32", settable: false);
        var init = AddInit(host);

        var (cs, swift) = Emit(module, typeDb, Hook(host, init),
            Hook(host, level.Accessors[0].Method, "Level_Get"), Hook(host, level.Accessors[1].Method, "Level_Set"),
            Hook(host, ceiling.Accessors[0].Method, "Ceiling_Get"));

        var bridge = Regex.Match(swift, @"final class __SBOverride_Host_\w+:[^\n]*\{[\s\S]*?\n}\n").Value;
        Assert.Contains("override var level: Swift.Int32 {", bridge);
        Assert.Contains("let p0 = newValue", bridge);
        Assert.Contains("return super.level", bridge);
        Assert.Contains("super.level = p0", bridge);
        Assert.Contains("override var ceiling: Swift.Int32 {", bridge);
        Assert.Single(Regex.Matches(bridge, @"\bset \{"));

        Assert.Contains("\"get_Level\"", cs);
        Assert.Contains("\"set_Level\"", cs);
        Assert.Contains("\"get_Ceiling\"", cs);
        Assert.Contains("((global::TestModule.Host)peer).Level = p0;", cs);
        Assert.Contains("*result = ((global::TestModule.Host)peer).Ceiling;", cs);
        Assert.Matches(@"SwiftDispatchedOverrides\(""TestModule\.Host\.Level"", ""TestModule\.Host\.Ceiling"", "".ctor\(\)""\)", cs);
    }

    [Fact]
    public void Module_NativeIntegerProperty_IsReachedThroughTheTypeCSharpProjectsIt()
    {
        // Swift's Int property is `int` in C#: the setter's mask lookup and the receiver's
        // assignment take the narrowed type, while Swift still passes the native-width value.
        var (module, typeDb) = CreateEnvironment();
        var host = CreateClass("Host", module);
        RegisterClass(typeDb, host);
        var span = AddProperty(host, "span", "Swift.Int", settable: true);
        var init = AddInit(host);

        var (cs, _) = Emit(module, typeDb, Hook(host, init),
            Hook(host, span.Accessors[0].Method, "Span_Get"), Hook(host, span.Accessors[1].Method, "Span_Set"));

        Assert.Contains("\"set_Span\", new global::System.Type[] { typeof(int) }", cs);
        Assert.Contains("nint p0)", cs);
        Assert.Contains("((global::TestModule.Host)peer).Span = global::Swift.Runtime.NativeIntegerNarrowing.ToInt32(p0, \"Span\");", cs);
        Assert.Contains("*result = ((global::TestModule.Host)peer).Span;", cs);
    }

    [Fact]
    public void Module_IntConvenienceConstructorOfAHookedInitializer_IsListedForTheAnalyzer()
    {
        // `init(seed: Int, flag: Bool)` allocates the bridge as `Host(nint, bool)`; the generated
        // `Host(int, bool)` chains to it and builds the same instance, so SB1004 must accept both.
        var (module, typeDb) = CreateEnvironment();
        var host = CreateClass("Host", module);
        RegisterClass(typeDb, host);
        var transform = AddMethod(host, "transform", "Swift.Int32", ("_", "x", "Swift.Int32"));
        var init = AddInit(host, ("seed", "seed", "Swift.Int"), ("flag", "flag", "Swift.Bool"));
        var other = AddInit(host, ("count", "count", "Swift.Int"));

        var (cs, _) = Emit(module, typeDb, context =>
        {
            context.RecordNativeIntConstructorForwarder(init, new[] { 0 });
            // The overload of an initializer that does not allocate the bridge stays unlisted.
            context.RecordNativeIntConstructorForwarder(other, new[] { 0 });
        }, Hook(host, init), Hook(host, transform, "Transform"));

        Assert.Contains(
            "[global::Swift.Runtime.SwiftDispatchedOverrides(\"TestModule.Host.Transform(System.Int32)\", \".ctor(System.IntPtr,System.Boolean)\", \".ctor(System.Int32,System.Boolean)\")]",
            cs);
    }

    [Fact]
    public void Module_PropertyWithAnAccessorThatIsNotHooked_IsNotDispatched()
    {
        // Swift overrides a property as a whole: a getter slot without its setter would leave the
        // bridge unable to declare the override.
        var (module, typeDb) = CreateEnvironment();
        var host = CreateClass("Host", module);
        RegisterClass(typeDb, host);
        var level = AddProperty(host, "level", "Swift.Int32", settable: true);
        var transform = AddMethod(host, "transform", "Swift.Int32", ("_", "x", "Swift.Int32"));
        var init = AddInit(host);

        var (cs, swift) = Emit(module, typeDb, Hook(host, init),
            Hook(host, level.Accessors[0].Method, "Level_Get"), Hook(host, transform, "Transform"));

        Assert.DoesNotContain("override var level", swift);
        Assert.Contains("override func transform(", swift);
        Assert.DoesNotContain("\"get_Level\"", cs);
        Assert.DoesNotContain("\"Level\"", cs);
    }

    [Fact]
    public void Module_EveryCSharpEntryPoint_HasAMatchingSwiftExport()
    {
        var (module, typeDb) = CreateEnvironment();
        var root = CreateClass("Root", module);
        var derived = CreateClass("Derived", module, root);
        RegisterClass(typeDb, root);
        RegisterClass(typeDb, derived);
        var transform = AddMethod(root, "transform", "Swift.Int32", ("_", "x", "Swift.Int32"));
        var reset = AddMethod(derived, "reset", "()");
        var rootInit = AddInit(root, ("seed", "seed", "Swift.Int32"));
        var derivedInit = AddInit(derived);

        var (cs, swift) = Emit(module, typeDb,
            Hook(root, rootInit), Hook(root, transform, "Transform"),
            Hook(derived, derivedInit), Hook(derived, reset, "Reset"));

        var imports = Regex.Matches(cs, "EntryPoint = \"(SBW_[^\"]+)\"").Select(m => m.Groups[1].Value).ToHashSet();
        var exports = Regex.Matches(swift, "@_cdecl\\(\"(SBW_[^\"]+)\"\\)").Select(m => m.Groups[1].Value).ToHashSet();
        Assert.NotEmpty(imports);
        Assert.Empty(imports.Except(exports));
        Assert.Equal(exports.Count, Regex.Matches(swift, "@_cdecl\\(").Count);

        // The descendant's bridge dispatches the inherited slot too, and is its own class.
        var derivedBridge = Regex.Match(swift, @"final class __SBOverride_Derived_\w+:[^\n]*\{[\s\S]*?\n}\n").Value;
        Assert.Contains("TestModule.Derived", derivedBridge);
        Assert.Contains("override func reset()", derivedBridge);
        Assert.Contains("override func transform(_ p0: Swift.Int32) -> Swift.Int32", derivedBridge);
        // Swift's implementation for a base call made from the root's forward method, on a
        // descendant's bridge instance too.
        Assert.Matches(@"func __sbSuper_Root_\w+_\w+\(_ p0: Swift\.Int32\) -> Swift\.Int32 \{\s*return super\.transform\(p0\)", derivedBridge);
    }

    [Fact]
    public void Module_SlotRedeclaredWithoutAHookBelowIt_IsNotDispatched()
    {
        // Derived overrides transform in Swift and its C# forward method is not hooked (say it
        // went through another path): a base call from a C# override would then dispatch back
        // into the bridge, so Derived's bridge must leave the slot to Swift.
        var (module, typeDb) = CreateEnvironment();
        var root = CreateClass("Root", module);
        var derived = CreateClass("Derived", module, root);
        RegisterClass(typeDb, root);
        RegisterClass(typeDb, derived);
        var transform = AddMethod(root, "transform", "Swift.Int32", ("_", "x", "Swift.Int32"));
        AddMethod(derived, "transform", "Swift.Int32", ("_", "x", "Swift.Int32")).IsOverride = true;
        var adjust = AddMethod(root, "adjust", "Swift.Int32", ("_", "x", "Swift.Int32"));
        var derivedInit = AddInit(derived);

        var (_, swift) = Emit(module, typeDb,
            Hook(root, transform, "Transform"), Hook(root, adjust, "Adjust"), Hook(derived, derivedInit));

        var derivedBridge = Regex.Match(swift, @"final class __SBOverride_Derived_\w+:[^\n]*\{[\s\S]*?\n}\n").Value;
        Assert.Contains("override func adjust(", derivedBridge);
        Assert.DoesNotContain("override func transform(", derivedBridge);
    }

    [Fact]
    public void Module_PropertyRedeclaredWithoutAHookBelowIt_IsNotDispatched()
    {
        // Derived overrides Root's open property with a `public` or `final` override, which a class
        // in another module cannot override again. The ABI marks the override on the property, not
        // on its accessors, so the property must still close the inherited slot: a bridge that
        // declared `override var level` over Derived would not compile.
        var (module, typeDb) = CreateEnvironment();
        var root = CreateClass("Root", module);
        var derived = CreateClass("Derived", module, root);
        RegisterClass(typeDb, root);
        RegisterClass(typeDb, derived);
        var level = AddProperty(root, "level", "Swift.Int32", settable: true);
        var redeclared = AddProperty(derived, "level", "Swift.Int32", settable: true);
        redeclared.IsOverride = true;
        redeclared.IsOpen = false;
        foreach (var accessor in redeclared.Accessors)
            accessor.Method.IsOpen = false;
        var adjust = AddMethod(root, "adjust", "Swift.Int32", ("_", "x", "Swift.Int32"));
        var derivedInit = AddInit(derived);

        var (_, swift) = Emit(module, typeDb,
            Hook(root, level.Accessors[0].Method, "Level_Get"), Hook(root, level.Accessors[1].Method, "Level_Set"),
            Hook(root, adjust, "Adjust"), Hook(derived, derivedInit));

        var derivedBridge = Regex.Match(swift, @"final class __SBOverride_Derived_\w+:[^\n]*\{[\s\S]*?\n}\n").Value;
        Assert.Contains("override func adjust(", derivedBridge);
        Assert.DoesNotContain("override var level", derivedBridge);
    }

    [Fact]
    public void Module_SlotOfAnAncestor_IsCalledAndNamedThroughTheClassDeclaringIt()
    {
        // Middle declares a different member under Root's C# name `Tally(int)` (C# `new`), so a
        // call of the root's slot through Middle would reach Middle's member, and a bare
        // `Tally(System.Int32)` entry would cover an override of it too.
        var (module, typeDb) = CreateEnvironment();
        var root = CreateClass("Root", module);
        var middle = CreateClass("Middle", module, root);
        RegisterClass(typeDb, root);
        RegisterClass(typeDb, middle);
        var tally = AddMethod(root, "tally", "Swift.Int32", ("_", "x", "Swift.Int32"));
        AddMethod(middle, "Tally", "Swift.String", ("_", "x", "Swift.Int32"));
        var middleInit = AddInit(middle);

        var (cs, _) = Emit(module, typeDb, Hook(root, tally, "Tally"), Hook(middle, middleInit));

        var middlePart = Regex.Match(cs, @"partial class Middle\n\{[\s\S]*?\n\}\n").Value;
        Assert.Contains("*result = ((global::TestModule.Root)peer).Tally(p0);", middlePart);
        Assert.DoesNotContain("((Middle)peer)", middlePart);
        Assert.Contains("[global::Swift.Runtime.SwiftDispatchedOverrides(\"TestModule.Root.Tally(System.Int32)\", \".ctor()\")]", cs);
    }

    [Fact]
    public void Module_HookOfAMemberThatWasNotEmitted_IsIgnored()
    {
        var (module, typeDb) = CreateEnvironment();
        var host = CreateClass("Host", module);
        RegisterClass(typeDb, host);
        var transform = AddMethod(host, "transform", "Swift.Int32", ("_", "x", "Swift.Int32"));
        var init = AddInit(host, ("seed", "seed", "Swift.Int32"));
        transform.WasEmitted = false;
        init.WasEmitted = false;

        var (cs, swift) = Emit(module, typeDb, Hook(host, init), Hook(host, transform, "Transform"));

        Assert.DoesNotContain("__SBOverride", swift);
        Assert.DoesNotContain("__SBOverride", cs);
    }

    [Fact]
    public void Module_ConstructorOfAClassWithNoSlots_AllocatesTheClassItself()
    {
        var (module, typeDb) = CreateEnvironment();
        var host = CreateClass("Host", module);
        RegisterClass(typeDb, host);
        var init = AddInit(host, ("seed", "seed", "Swift.Int32"));

        var (cs, swift) = Emit(module, typeDb, Hook(host, init));

        Assert.DoesNotContain("final class", swift);
        Assert.Contains("private static ulong __SBOverrideBegin(Host peer) => 0;", cs);
        Assert.DoesNotContain("SwiftDispatchedOverrides", cs);
        Assert.DoesNotContain("LibraryImport", cs);
    }

    [Fact]
    public void Module_CapsABridgeAtSixtyFourSlots()
    {
        var (module, typeDb) = CreateEnvironment();
        var host = CreateClass("Host", module);
        RegisterClass(typeDb, host);
        var hooks = new List<ClassOverrideHook> { Hook(host, AddInit(host)) };
        for (var i = 0; i < ClassOverrideBridgeEmitter.MaxSlots + 3; i++)
            hooks.Add(Hook(host, AddMethod(host, $"slot{i}", "()"), $"Slot{i}"));

        var (cs, swift) = Emit(module, typeDb, hooks.ToArray());

        Assert.Equal(ClassOverrideBridgeEmitter.MaxSlots, Regex.Matches(swift, "override func slot").Count);
        // The rest stay forward-only, so SB1004 keeps warning about their overrides.
        Assert.Contains($"\"TestModule.Host.Slot{ClassOverrideBridgeEmitter.MaxSlots - 1}()\"", cs);
        Assert.DoesNotContain($"\"TestModule.Host.Slot{ClassOverrideBridgeEmitter.MaxSlots}()\"", cs);
    }

    [Fact]
    public void Module_CovariantOverride_TakesItsBaseSlot()
    {
        // Special overrides make() -> Product with make() -> Special: one slot, Special's signature.
        var (module, typeDb) = CreateEnvironment();
        var product = CreateClass("Product", module);
        var special = CreateClass("Special", module, product);
        module.Types.Add(product);
        module.Types.Add(special);
        RegisterClass(typeDb, product);
        RegisterClass(typeDb, special);
        var baseMake = AddMethod(product, "make", "TestModule.Product");
        var make = AddMethod(special, "make", "TestModule.Special");
        make.IsOverride = true;
        var init = AddInit(special);

        var (_, swift) = Emit(module, typeDb, Hook(product, baseMake, "Make"), Hook(special, make, "Make"), Hook(special, init));

        var bridge = Regex.Match(swift, @"final class __SBOverride_Special_\w+:[^\n]*\{[\s\S]*?\n}\n").Value;
        Assert.Single(Regex.Matches(bridge, @"override func make\("));
        Assert.Contains("override func make() -> TestModule.Special", bridge);
    }

    [Fact]
    public void Module_UnhookedOverrideOfAnOptionalOverload_KeepsTheNonOptionalSlot()
    {
        // Root has transform(_: Int32) and transform(_: Int32?); Derived overrides only the second.
        var (module, typeDb) = CreateEnvironment();
        var root = CreateClass("Root", module);
        var derived = CreateClass("Derived", module, root);
        RegisterClass(typeDb, root);
        RegisterClass(typeDb, derived);
        var transform = AddMethod(root, "transform", "Swift.Int32", ("_", "x", "Swift.Int32"));
        AddMethod(root, "transform", "Swift.Int32", ("_", "x", "Swift.Optional"));
        var overload = AddMethod(derived, "transform", "Swift.Int32", ("_", "x", "Swift.Optional"));
        overload.IsOverride = true;
        var derivedInit = AddInit(derived);

        var (_, swift) = Emit(module, typeDb, Hook(root, transform, "Transform"), Hook(derived, derivedInit));

        var derivedBridge = Regex.Match(swift, @"final class __SBOverride_Derived_\w+:[^\n]*\{[\s\S]*?\n}\n").Value;
        Assert.Contains("override func transform(_ p0: Swift.Int32)", derivedBridge);
    }

    [Fact]
    public void Module_NewMemberSharingAnInheritedSlotsKey_KeepsTheSlot()
    {
        // Derived declares transform(_: Int32) -> String beside Root's transform(_: Int32) -> Int32:
        // Swift overloads on the result, so it overrides nothing and Root's slot stays dispatched.
        var (module, typeDb) = CreateEnvironment();
        var root = CreateClass("Root", module);
        var derived = CreateClass("Derived", module, root);
        RegisterClass(typeDb, root);
        RegisterClass(typeDb, derived);
        var transform = AddMethod(root, "transform", "Swift.Int32", ("_", "x", "Swift.Int32"));
        AddMethod(derived, "transform", "Swift.String", ("_", "x", "Swift.Int32"));
        var derivedInit = AddInit(derived);

        var (_, swift) = Emit(module, typeDb, Hook(root, transform, "Transform"), Hook(derived, derivedInit));

        var derivedBridge = Regex.Match(swift, @"final class __SBOverride_Derived_\w+:[^\n]*\{[\s\S]*?\n}\n").Value;
        Assert.Contains("override func transform(_ p0: Swift.Int32) -> Swift.Int32", derivedBridge);
    }

    [Fact]
    public void Module_UnhookedOverrideThatWidensAParameter_HidesTheInheritedSlot()
    {
        // Derived overrides transform(_: Int32) with transform(_: Int32?), which has no slot shape.
        var (module, typeDb) = CreateEnvironment();
        var root = CreateClass("Root", module);
        var derived = CreateClass("Derived", module, root);
        RegisterClass(typeDb, root);
        RegisterClass(typeDb, derived);
        var transform = AddMethod(root, "transform", "Swift.Int32", ("_", "x", "Swift.Int32"));
        var adjust = AddMethod(root, "adjust", "Swift.Int32", ("_", "x", "Swift.Int32"));
        var widened = AddMethod(derived, "transform", "Swift.Int32", ("_", "x", "Swift.Optional"));
        widened.IsOverride = true;
        var derivedInit = AddInit(derived);

        var (_, swift) = Emit(module, typeDb,
            Hook(root, transform, "Transform"), Hook(root, adjust, "Adjust"), Hook(derived, derivedInit));

        var derivedBridge = Regex.Match(swift, @"final class __SBOverride_Derived_\w+:[^\n]*\{[\s\S]*?\n}\n").Value;
        Assert.Contains("override func adjust(", derivedBridge);
        Assert.DoesNotContain("override func transform(", derivedBridge);
    }

    [Fact]
    public void OverrideOfADefaultedDeclaration_StaysForwardOnly()
    {
        // Root declares demo(seed: Int32 = 1, value: Int32); Leaf overrides it without the default,
        // and its C# class still inherits Root's shorter Demo(value) overload.
        var (module, _) = CreateEnvironment();
        var root = CreateClass("Root", module);
        var leaf = CreateClass("Leaf", module, root);
        var rootDemo = AddMethod(root, "demo", "Swift.Int32", ("seed", "seed", "Swift.Int32"), ("value", "value", "Swift.Int32"));
        rootDemo.CSSignature[1].HasDefaultArg = true;
        var leafDemo = AddMethod(leaf, "demo", "Swift.Int32", ("seed", "seed", "Swift.Int32"), ("value", "value", "Swift.Int32"));
        leafDemo.IsOverride = true;
        var leafOther = AddMethod(leaf, "other", "Swift.Int32", ("seed", "seed", "Swift.Int32"), ("value", "value", "Swift.Int32"));
        leafOther.IsOverride = true;

        Assert.False(ClassOverrideBridge.IsSwiftOverridable(leafDemo));
        Assert.True(ClassOverrideBridge.IsSwiftOverridable(leafOther));
    }

    [Fact]
    public void OverrideOfAnOverloadBesideADefaultedOne_IsOverridable()
    {
        // Root declares value(_: Int32) and value(_: Bool = false); Leaf overrides the first, which
        // has no default, so no shorter overload of it exists.
        var (module, _) = CreateEnvironment();
        var root = CreateClass("Root", module);
        var leaf = CreateClass("Leaf", module, root);
        AddMethod(root, "value", "Swift.Int32", ("_", "x", "Swift.Int32"));
        var defaulted = AddMethod(root, "value", "Swift.Int32", ("_", "x", "Swift.Bool"));
        defaulted.CSSignature[1].HasDefaultArg = true;
        var leafValue = AddMethod(leaf, "value", "Swift.Int32", ("_", "x", "Swift.Int32"));
        leafValue.IsOverride = true;
        var leafWidened = AddMethod(leaf, "value", "Swift.Int32", ("_", "x", "Swift.Optional"));
        leafWidened.IsOverride = true;

        Assert.True(ClassOverrideBridge.IsSwiftOverridable(leafValue));
        // Matching no declaration exactly, it may widen either, the defaulted one included.
        Assert.False(ClassOverrideBridge.IsSwiftOverridable(leafWidened));
    }

    [Fact]
    public void Module_UnhookedOverrideMatchingAnotherOverloadsParametersOnly_HidesTheInheritedSlot()
    {
        // Root has transform(_: Int32) -> Int32 and transform(_: Int32?) -> String. Derived's
        // transform(_: Int32?) -> Int32 widens the first; it overrides no String-returning member.
        var (module, typeDb) = CreateEnvironment();
        var root = CreateClass("Root", module);
        var derived = CreateClass("Derived", module, root);
        RegisterClass(typeDb, root);
        RegisterClass(typeDb, derived);
        var transform = AddMethod(root, "transform", "Swift.Int32", ("_", "x", "Swift.Int32"));
        AddMethod(root, "transform", "Swift.String", ("_", "x", "Swift.Optional"));
        var adjust = AddMethod(root, "adjust", "Swift.Int32", ("_", "x", "Swift.Int32"));
        var widened = AddMethod(derived, "transform", "Swift.Int32", ("_", "x", "Swift.Optional"));
        widened.IsOverride = true;
        var derivedInit = AddInit(derived);

        var (_, swift) = Emit(module, typeDb,
            Hook(root, transform, "Transform"), Hook(root, adjust, "Adjust"), Hook(derived, derivedInit));

        var derivedBridge = Regex.Match(swift, @"final class __SBOverride_Derived_\w+:[^\n]*\{[\s\S]*?\n}\n").Value;
        Assert.Contains("override func adjust(", derivedBridge);
        Assert.DoesNotContain("override func transform(", derivedBridge);
    }

    [Fact]
    public void Module_HookedOverrideThatWidensAParameter_HidesTheInheritedSlot()
    {
        // Root has transform(_: Special); Derived overrides it with transform(_: Product), Special's
        // superclass. Both are hooked; the bridge can override only Derived's.
        var (module, typeDb) = CreateEnvironment();
        var product = CreateClass("Product", module);
        var special = CreateClass("Special", module, product);
        var root = CreateClass("Root", module);
        var derived = CreateClass("Derived", module, root);
        foreach (var c in new[] { product, special, root, derived })
        {
            module.Types.Add(c);
            RegisterClass(typeDb, c);
        }
        var transform = AddMethod(root, "transform", "Swift.Int32", ("_", "x", "TestModule.Special"));
        var widened = AddMethod(derived, "transform", "Swift.Int32", ("_", "x", "TestModule.Product"));
        widened.IsOverride = true;
        var derivedInit = AddInit(derived);

        var (_, swift) = Emit(module, typeDb,
            Hook(root, transform, "Transform"), Hook(derived, widened, "Transform"), Hook(derived, derivedInit));

        var derivedBridge = Regex.Match(swift, @"final class __SBOverride_Derived_\w+:[^\n]*\{[\s\S]*?\n}\n").Value;
        Assert.Single(Regex.Matches(derivedBridge, @"override func transform\("));
        Assert.Contains("override func transform(_ p0: TestModule.Product)", derivedBridge);
    }

    // ==================== Helpers ====================

    private static ClassOverrideHook Hook(ClassDecl c, MethodDecl m, string? csName = null) =>
        new(c, m, csName ?? c.Name);

    private static (string Cs, string Swift) Emit(ModuleDecl module, TypeDatabase typeDb, params ClassOverrideHook[] hooks) =>
        Emit(module, typeDb, _ => { }, hooks);

    private static (string Cs, string Swift) Emit(
        ModuleDecl module, TypeDatabase typeDb, Action<ModuleEmissionContext> record, params ClassOverrideHook[] hooks)
    {
        var context = new ModuleEmissionContext();
        record(context);
        foreach (var hook in hooks)
            context.RecordClassOverrideHook(hook);
        var cs = new StringWriter();
        var swift = new StringWriter();
        var csWriter = new CSharpWriter(cs);
        var swiftWriter = new SwiftWriter(swift);
        ClassOverrideBridgeEmitter.EmitForModule(csWriter, swiftWriter, module, typeDb, context);
        csWriter.Flush();
        swiftWriter.Flush();
        return (cs.ToString(), swift.ToString());
    }

    private static (ModuleDecl Module, TypeDatabase TypeDb) CreateEnvironment()
    {
        var typeDb = new TypeDatabase { AsyncLibraryName = "TestModuleSwiftBindings" };
        var moduleDb = new ModuleTypeDatabase("TestModule", "/tmp/TestModule.dylib");
        typeDb.AddModuleDatabase(moduleDb);
        s_modules.Add(typeDb, moduleDb);
        var module = new ModuleDecl
        {
            Name = "TestModule",
            Properties = new List<PropertyDecl>(),
            Methods = new List<MethodDecl>(),
            Types = new List<TypeDecl>(),
            Dependencies = new List<string>(),
            Protocols = new List<ProtocolDecl>(),
            ParentDecl = null,
            ModuleDecl = null,
        };
        return (module, typeDb);
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<TypeDatabase, ModuleTypeDatabase> s_modules = new();

    private static void RegisterClass(TypeDatabase typeDb, ClassDecl c)
    {
        (s_modules.TryGetValue(typeDb, out var moduleDb) ? moduleDb : throw new InvalidOperationException()).RegisterType(c.SwiftTypeName, new TypeRecord
        {
            CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", c.Name),
            SwiftTypeName = c.SwiftTypeName,
            MetadataAccessor = $"$s10TestModule{c.Name.Length}{c.Name}CMa",
            Flags = TypeRecordFlags.RequiresMemoryManagement,
            Kind = TypeRecordKind.Class,
        });
    }

    private static ClassDecl CreateClass(string name, ModuleDecl module, ClassDecl? superclass = null)
    {
        var decl = new ClassDecl
        {
            Name = name,
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"TestModule.{name}"),
            MangledName = $"$s10TestModule{name.Length}{name}C",
            Properties = new List<PropertyDecl>(),
            Methods = new List<MethodDecl>(),
            Types = new List<TypeDecl>(),
            Operators = new List<OperatorDecl>(),
            Subscripts = new List<SubscriptDecl>(),
            GenericParameters = new List<GenericArgumentDecl>(),
            Conformances = new List<TypeConformance>(),
            ParentDecl = module,
            ModuleDecl = module,
            IsOpen = true,
        };
        if (superclass != null)
        {
            decl.ResolvedSuperclass = superclass;
            decl.SuperclassUsr = $"s:10TestModule{superclass.Name.Length}{superclass.Name}C";
        }
        return decl;
    }

    private static MethodDecl AddMethod(ClassDecl c, string name, string result, params (string Label, string Name, string Type)[] parameters)
    {
        var method = NewMethod(c, name, isConstructor: false, result, parameters);
        method.IsOpen = true;
        return method;
    }

    private static PropertyDecl AddProperty(ClassDecl c, string name, string type, bool settable)
    {
        var getter = NewMethod(c, $"{name}_Get", isConstructor: false, type, Array.Empty<(string, string, string)>());
        getter.IsSynthesizedAccessor = true;
        c.Methods.Remove(getter);
        var accessors = new List<AccessorDecl> { new GetAccessorDecl { Method = getter } };
        if (settable)
        {
            var setter = NewMethod(c, $"{name}_Set", isConstructor: false, "()", new[] { ("value", "", type) });
            setter.IsSynthesizedAccessor = true;
            c.Methods.Remove(setter);
            accessors.Add(new SetAccessorDecl { Method = setter });
        }
        var property = new PropertyDecl
        {
            Name = name,
            SwiftTypeSpec = new NamedTypeSpec(type),
            HasStorage = true,
            IsStatic = false,
            Accessors = accessors,
            IsOpen = true,
            ParentDecl = c,
            ModuleDecl = c.ModuleDecl,
        };
        c.Properties.Add(property);
        return property;
    }

    private static MethodDecl AddInit(ClassDecl c, params (string Label, string Name, string Type)[] parameters)
    {
        var method = NewMethod(c, "init", isConstructor: true, $"TestModule.{c.Name}", parameters);
        method.InitializerKind = SwiftInitializerKind.Designated;
        return method;
    }

    private static MethodDecl NewMethod(ClassDecl c, string name, bool isConstructor, string result, (string Label, string Name, string Type)[] parameters)
    {
        var module = c.ModuleDecl!;
        var signature = new List<ArgumentDecl> { Arg("", "", result, module) };
        signature.AddRange(parameters.Select(p => Arg(p.Label, p.Name, p.Type, module)));
        var method = new MethodDecl
        {
            Name = name,
            MangledName = $"$s10TestModule{c.Name.Length}{c.Name}C{name.Length}{name}",
            MethodType = MethodType.Instance,
            IsConstructor = isConstructor,
            CSSignature = signature,
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = c,
            ModuleDecl = module,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false,
        };
        method.MarkEmitted();
        c.Methods.Add(method);
        return method;
    }

    private static ArgumentDecl Arg(string label, string name, string type, ModuleDecl module) => new()
    {
        Name = label == "_" ? "" : label,
        PrivateName = name,
        SwiftTypeSpec = type == "()" ? TupleTypeSpec.Empty : new NamedTypeSpec(type),
        HasDefaultArg = false,
        IsInOut = false,
        IsGeneric = false,
        ParentDecl = null,
        ModuleDecl = module,
    };
}
