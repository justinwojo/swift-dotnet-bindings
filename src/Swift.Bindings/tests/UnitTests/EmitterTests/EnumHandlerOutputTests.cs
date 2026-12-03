// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BindingsGeneration.Tests;

public class EnumHandlerOutputTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Emit_NonSimpleRawRepresentableEnum_DestroysOnlyInitializedOptional(bool stringRawValue)
    {
        // A non-simple RawRepresentable model reaches the class factory; ordinary simple
        // raw enums use a separate managed-enum projection and cannot exercise this branch.
        var database = stringRawValue ? CreateXCFrameworkTypeDatabaseWithString() : CreateTypeDatabaseWithString();
        var module = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var declaration = CreateEnumDecl("RawValue", module, isFrozen: false);
        declaration.RawValueTypeName = stringRawValue ? "String" : "Int";
        declaration.Cases.Add(CreateCase("empty"));
        var payload = CreateCase("payload");
        payload.AssociatedValues.Add(new NamedTypeSpec("Swift.Int"));
        declaration.Cases.Add(payload);
        declaration.Methods.Add(stringRawValue
            ? CreateStringRawValueInitializer(declaration, module)
            : CreateRawValueInitializer(declaration, module));

        var (output, _) = EmitEnum(declaration, database);
        var factoryStart = output.IndexOf(" FromRawValue(", StringComparison.Ordinal);
        Assert.True(factoryStart >= 0, output);
        var factory = output.Substring(factoryStart);
        var raw = factory.IndexOf("bool resultInitialized = false;", StringComparison.Ordinal);
        var call = factory.IndexOf("PInvoke_InitWithRawValue", StringComparison.Ordinal);
        var live = factory.IndexOf("resultInitialized = true;", StringComparison.Ordinal);
        var tag = factory.IndexOf("uint tag =", StringComparison.Ordinal);
        var destroy = factory.IndexOf("optionalMetadata.ValueWitnessTable->Destroy", StringComparison.Ordinal);
        Assert.True(raw >= 0 && raw < call && call < live && live < tag && tag < destroy, factory);
        Assert.Contains("if (resultInitialized)", factory.Substring(tag, destroy - tag));
        Assert.True(factory.IndexOf("NativeMemory.Free(resultBuffer);", StringComparison.Ordinal) > destroy, factory);
    }

    /// <summary>
    /// FromRawValue reaches init(rawValue:), directly or through its wrapper, so it refuses below the
    /// initializer's floor merged with the enum's, advertises it, and the wrapper is exported at it.
    /// An initializer the OS gained after the enum (an inferred floor) is the case this catches.
    /// </summary>
    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    [InlineData(true, true, true)]
    [InlineData(false, false, true)]
    [InlineData(true, false, true)]
    public void Emit_RawValueFactory_RefusesBelowTheInitializersFloor(bool isFrozen, bool stringRawValue, bool xcframework)
    {
        var database = xcframework ? CreateXCFrameworkTypeDatabaseWithString() : CreateTypeDatabaseWithString();
        var module = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var declaration = CreateEnumDecl("Stage", module, isFrozen);
        // Without a wrapper a frozen enum's FromRawValue binds only the one-byte Optional<Self> of a
        // payload-free enum, which an integral raw type would project as a C# enum instead.
        var directFrozen = isFrozen && !xcframework;
        declaration.RawValueTypeName = stringRawValue ? "String" : directFrozen ? "Double" : "Int";
        declaration.AvailabilityAnnotations = new List<AvailabilityAnnotation> { new("iOS", "13.0", null, null, false, false, null, null) };
        declaration.Cases.Add(CreateCase("early"));
        if (directFrozen)
        {
            declaration.Cases.Add(CreateCase("late"));
        }
        else
        {
            var payload = CreateCase("payload");
            payload.AssociatedValues.Add(new NamedTypeSpec("Swift.Int"));
            declaration.Cases.Add(payload);
        }
        var initializer = stringRawValue
            ? CreateStringRawValueInitializer(declaration, module)
            : directFrozen
                ? CreateTypedRawValueInitializer(declaration, module, "Swift.Double")
                : CreateRawValueInitializer(declaration, module);
        initializer.AvailabilityAnnotations = new List<AvailabilityAnnotation>
        {
            new("iOS", "27.2", null, null, false, false, null, null) { IsRuntimeSupportFloor = true, IsInferredOsFloor = true },
        };
        declaration.Methods.Add(initializer);

        var (output, swift) = EmitEnum(declaration, database);

        EqualityFloorEmissionTests.AssertRefusesBefore(output, "FromRawValue(", "PInvoke_InitWithRawValue", "\"ios\", 27, 2");
        Assert.Contains("SupportedOSPlatform(\"ios27.2\")", EqualityFloorEmissionTests.AttributesBefore(output, $"public static {(stringRawValue || !isFrozen || directFrozen ? "unsafe " : "")}Stage? FromRawValue("));
        var wrapper = swift.IndexOf("@_cdecl(\"SBW_TestModule_Stage_InitWithRawValue\")", StringComparison.Ordinal);
        if (xcframework)
        {
            Assert.True(wrapper > 0, swift);
            var preamble = swift[..wrapper];
            Assert.Contains("@available(iOS 27.2, *)", preamble[(preamble.LastIndexOf('}') + 1)..]);
        }
        else
        {
            Assert.True(wrapper < 0, swift);
        }
    }

    /// <summary>
    /// An enum can declare another init(rawValue:) beside the RawRepresentable one. FromRawValue binds
    /// the one taking the raw type, so it takes that initializer's floor and calls its symbol, whichever
    /// is declared first.
    /// </summary>
    [Fact]
    public void Emit_RawValueFactory_BindsTheInitializerTakingTheRawType_NotAnotherRawValueOverload()
    {
        var database = CreateTypeDatabaseWithString();
        var module = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var declaration = CreateEnumDecl("Stage", module, isFrozen: false);
        declaration.RawValueTypeName = "Int";
        declaration.Cases.Add(CreateCase("early"));
        var payload = CreateCase("payload");
        payload.AssociatedValues.Add(new NamedTypeSpec("Swift.Int"));
        declaration.Cases.Add(payload);
        declaration.Methods.Add(CreateTypedRawValueInitializer(declaration, module, "Swift.String") with
        {
            MangledName = "$s10TestModule5StageO8rawValueACSgSS_tcfC",
        });
        var initializer = CreateRawValueInitializer(declaration, module) with { MangledName = "$s10TestModule5StageO8rawValueACSgSi_tcfC" };
        initializer.AvailabilityAnnotations = new List<AvailabilityAnnotation>
        {
            new("iOS", "27.2", null, null, false, false, null, null) { IsRuntimeSupportFloor = true, IsInferredOsFloor = true },
        };
        declaration.Methods.Add(initializer);

        var (output, _) = EmitEnum(declaration, database);

        EqualityFloorEmissionTests.AssertRefusesBefore(output, "FromRawValue(", "PInvoke_InitWithRawValue", "\"ios\", 27, 2");
        Assert.Contains($"EntryPoint = \"{initializer.MangledName}\"", output);
    }

    /// <summary>
    /// The initializer FromRawValue binds is the one the wrappers call, labeled <c>rawValue:</c> and
    /// taking the raw type itself by value: an unlabeled <c>init(_ rawValue:)</c>, a labeled one taking
    /// another module's type of the same name, or one taking the raw type <c>inout</c>, declared ahead
    /// of it does not take its place.
    /// </summary>
    [Theory]
    [InlineData("", "Swift.Int", false)]
    [InlineData("rawValue", "Other.Int", false)]
    [InlineData("rawValue", "Swift.Int", true)]
    public void Emit_RawValueFactory_BindsTheLabeledInitializerTakingTheRawType(string decoyLabel, string decoyType, bool decoyInOut)
    {
        var database = CreateTypeDatabaseWithString();
        var module = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var declaration = CreateEnumDecl("Stage", module, isFrozen: false);
        declaration.RawValueTypeName = "Int";
        declaration.Cases.Add(CreateCase("early"));
        var payload = CreateCase("payload");
        payload.AssociatedValues.Add(new NamedTypeSpec("Swift.Int"));
        declaration.Cases.Add(payload);
        var decoy = CreateTypedRawValueInitializer(declaration, module, decoyType) with { MangledName = "$s10TestModule5StageOyACSgSicfC" };
        decoy.CSSignature[1].Name = decoyLabel;
        decoy.CSSignature[1].PrivateName = "rawValue";
        decoy.CSSignature[1].IsInOut = decoyInOut;
        declaration.Methods.Add(decoy);
        var initializer = CreateRawValueInitializer(declaration, module) with { MangledName = "$s10TestModule5StageO8rawValueACSgSi_tcfC" };
        declaration.Methods.Add(initializer);

        var (output, _) = EmitEnum(declaration, database);

        Assert.Contains($"EntryPoint = \"{initializer.MangledName}\"", output);
        Assert.DoesNotContain(decoy.MangledName, output);
    }

    /// <summary>
    /// The raw-value P/Invokes declare a synchronous, non-throwing, non-generic call. An async,
    /// throwing or generic <c>init(rawValue:)</c> taking the raw type has another convention (an async
    /// context, the error register, metadata arguments), so declaring one ahead of the plain
    /// initializer does not make FromRawValue bind its symbol or floor.
    /// </summary>
    [Theory]
    [InlineData("async")]
    [InlineData("throws")]
    [InlineData("generic")]
    public void Emit_RawValueFactory_SkipsAConventionChangingRawValueOverload(string variant)
    {
        var database = CreateTypeDatabaseWithString();
        var module = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var declaration = CreateEnumDecl("Stage", module, isFrozen: false);
        declaration.RawValueTypeName = "Int";
        declaration.Cases.Add(CreateCase("early"));
        var payload = CreateCase("payload");
        payload.AssociatedValues.Add(new NamedTypeSpec("Swift.Int"));
        declaration.Cases.Add(payload);
        var decoy = CreateRawValueInitializer(declaration, module) with
        {
            MangledName = "$s10TestModule5StageO8rawValueACSgSi_tYacfC",
            IsAsync = variant == "async",
            Throws = variant == "throws",
            GenericParameters = variant == "generic"
                ? new List<GenericArgumentDecl> { new("τ_0_0", "T", new List<GenericParameterConformance>(), new List<GenericParameterConformance>()) }
                : new List<GenericArgumentDecl>(),
        };
        decoy.AvailabilityAnnotations = new List<AvailabilityAnnotation> { new("iOS", "99.0", null, null, false, false, null, null) };
        declaration.Methods.Add(decoy);
        var initializer = CreateRawValueInitializer(declaration, module) with { MangledName = "$s10TestModule5StageO8rawValueACSgSi_tcfC" };
        declaration.Methods.Add(initializer);

        var (output, _) = EmitEnum(declaration, database);

        Assert.Contains($"EntryPoint = \"{initializer.MangledName}\"", output);
        Assert.DoesNotContain(decoy.MangledName, output);
        Assert.DoesNotContain("\"ios\", 99, 0", output);
    }

    /// <summary>
    /// An initializer async only because of its type's isolation has a synchronous symbol, so it is
    /// still the one FromRawValue binds.
    /// </summary>
    [Fact]
    public void Emit_RawValueFactory_BindsAnInitializerAsyncOnlyByIsolation()
    {
        var database = CreateTypeDatabaseWithString();
        var module = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var declaration = CreateEnumDecl("Stage", module, isFrozen: false);
        declaration.RawValueTypeName = "Int";
        declaration.Cases.Add(CreateCase("early"));
        var payload = CreateCase("payload");
        payload.AssociatedValues.Add(new NamedTypeSpec("Swift.Int"));
        declaration.Cases.Add(payload);
        var initializer = CreateRawValueInitializer(declaration, module) with
        {
            MangledName = "$s10TestModule5StageO8rawValueACSgSi_tcfC",
            IsAsync = true,
            IsAsyncByIsolation = true,
        };
        declaration.Methods.Add(initializer);

        var (output, _) = EmitEnum(declaration, database);

        Assert.Contains($"EntryPoint = \"{initializer.MangledName}\"", output);
    }

    /// <summary>
    /// With no initializer naming the raw type, a single labeled by-value one is taken as the witness
    /// (a raw type spelled through a typealias); with two, nothing says which the witness is, and an
    /// unlabeled or inout one is never it, so FromRawValue binds neither.
    /// </summary>
    [Theory]
    [InlineData(1, false, true)]
    [InlineData(2, false, false)]
    [InlineData(1, true, false)]
    public void Emit_RawValueFactory_FallsBackOnlyToAnUnambiguousLabeledInitializer(int count, bool inOut, bool binds)
    {
        var database = CreateTypeDatabaseWithString();
        var module = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var declaration = CreateEnumDecl("Stage", module, isFrozen: false);
        declaration.RawValueTypeName = "Int";
        declaration.Cases.Add(CreateCase("early"));
        var payload = CreateCase("payload");
        payload.AssociatedValues.Add(new NamedTypeSpec("Swift.Int"));
        declaration.Cases.Add(payload);
        var symbols = new List<string>();
        for (var i = 0; i < count; i++)
        {
            var candidate = CreateTypedRawValueInitializer(declaration, module, $"Other.Code{i}") with
            {
                MangledName = $"$s10TestModule5StageO8rawValueAC5Other5Code{i}V_tcfC",
            };
            candidate.CSSignature[1].IsInOut = inOut;
            declaration.Methods.Add(candidate);
            symbols.Add(candidate.MangledName);
        }

        var (output, _) = EmitEnum(declaration, database);

        if (binds)
            Assert.Contains($"EntryPoint = \"{symbols[0]}\"", output);
        foreach (var symbol in binds ? symbols.Skip(1) : symbols)
            Assert.DoesNotContain(symbol, output);
        Assert.Equal(binds, output.Contains("FromRawValue(", StringComparison.Ordinal));
    }

    /// <summary>
    /// Without a wrapper library a raw enum's case accessors build their case from its tag. The ABI
    /// JSON carries no raw values, so the case's ordinal is not one: looking the case up through
    /// FromRawValue(ordinal) throws or lands on another case whenever the raw values are not 0..n-1.
    /// Not calling init(rawValue:), the accessor does not take on its floor; FromRawValue keeps it.
    /// </summary>
    [Fact]
    public void Emit_RawEnumCaseAccessorWithoutWrapper_BuildsItsCaseFromItsTag()
    {
        var database = CreateTypeDatabaseWithString();
        var module = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var declaration = CreateEnumDecl("Stage", module, isFrozen: false);
        declaration.RawValueTypeName = "Int";
        declaration.Cases.Add(CreateCase("early"));
        var payload = CreateCase("payload");
        payload.AssociatedValues.Add(new NamedTypeSpec("Swift.Int"));
        declaration.Cases.Add(payload);
        var initializer = CreateRawValueInitializer(declaration, module);
        initializer.AvailabilityAnnotations = new List<AvailabilityAnnotation> { new("iOS", "27.2", null, null, false, false, null, null) };
        declaration.Methods.Add(initializer);

        var (output, _) = EmitEnum(declaration, database);

        Assert.DoesNotMatch(@"FromRawValue\(\d+\)", output);
        var accessor = MemberBody(output, "_lazy_early");
        Assert.Contains("DestructiveInjectEnumTag", accessor);
        Assert.DoesNotContain("FromRawValue", accessor);
        Assert.DoesNotContain("SupportedOSPlatform(\"ios27.2\")", EqualityFloorEmissionTests.AttributesBefore(output, "public static Stage Early"));
        Assert.Contains("SupportedOSPlatform(\"ios27.2\")", EqualityFloorEmissionTests.AttributesBefore(output, "public static unsafe Stage? FromRawValue"));
    }

    /// <summary>
    /// Direct mode, frozen payload-free enum: init(rawValue:) returns Optional&lt;Self&gt; as one byte
    /// (the case, or a spare value for nil). The import declares that byte, not a pointer the binding
    /// would wrap as the case's storage, and the Optional's own value witnesses decide nil.
    /// </summary>
    [Theory]
    [InlineData("Double", "Swift.Double", "double")]
    [InlineData("Float", "Swift.Float", "float")]
    public void Emit_FrozenRawEnumWithoutWrapper_ReadsTheOneByteOptional(string rawType, string swiftRawType, string csharpRawType)
    {
        var database = CreateTypeDatabase();
        var module = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var declaration = CreateEnumDecl("Scale", module, isFrozen: true);
        declaration.RawValueTypeName = rawType;
        declaration.Cases.Add(CreateCase("half"));
        declaration.Cases.Add(CreateCase("whole"));
        declaration.Cases.Add(CreateCase("twice"));
        declaration.Methods.Add(CreateTypedRawValueInitializer(declaration, module, swiftRawType));

        var (output, swift) = EmitEnum(declaration, database);

        Assert.Matches($@"\bbyte PInvoke_InitWithRawValue\({csharpRawType} rawValue\)", output);
        Assert.DoesNotMatch(@"IntPtr\s+PInvoke_InitWithRawValue\(", output);
        Assert.DoesNotContain("IntPtr resultPtr", output);
        var factory = MemberBody(output, "Scale? FromRawValue(");
        Assert.Contains("PInvokesForSwiftOptional_MetadataAccessor", factory);
        Assert.Contains("GetEnumTag(", factory);
        Assert.Contains("InitializeWithCopy(", factory);
        Assert.Contains("EntryPoint = \"$sSqMa\"", output);
        Assert.DoesNotContain("SBW_", output);
        Assert.DoesNotContain("SBW_", swift);
        Assert.DoesNotMatch(@"FromRawValue\(\d+\)", output);
        Assert.Contains("DestructiveInjectEnumTag", MemberBody(output, "_lazy_twice"));
    }

    /// <summary>
    /// Direct mode, a generic raw-value enum whose parameter carries a protocol requirement: Swift's
    /// init(rawValue:) takes the requirement's witness table after the parameter's metadata, exactly
    /// as the type's metadata accessor does, so the import takes both (frozen and resilient lowering).
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Emit_ConstrainedGenericRawEnumWithoutWrapper_PassesTheWitnessTableToTheInitializer(bool isFrozen)
    {
        var database = CreateTypeDatabaseWithStringAndProtocol("TestModule", "Weighing");
        var module = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var declaration = CreateEnumDecl("Scale", module, isFrozen);
        declaration.RawValueTypeName = "Double";
        declaration.GenericParameters.Add(new GenericArgumentDecl(
            "τ_0_0",
            "T",
            new List<GenericParameterConformance>
            {
                new(Array.Empty<string>(), SwiftTypeName.FromModuleQualifiedName("TestModule.Weighing"), ConformanceKind.Protocol)
            },
            new List<GenericParameterConformance>()));
        declaration.Cases.Add(CreateCase("half"));
        declaration.Cases.Add(CreateCase("whole"));
        declaration.Methods.Add(CreateTypedRawValueInitializer(declaration, module, "Swift.Double"));

        var (output, _) = EmitEnum(declaration, database);

        var import = Regex.Match(output, @"PInvoke_InitWithRawValue\w*\(([^)]*)\);");
        Assert.True(import.Success, output);
        Assert.Matches(@"IntPtr tMetadata, IntPtr tWeighing\w*PWT$", import.Groups[1].Value);
        var call = Regex.Match(MemberBody(output, "FromRawValue("), @"PInvoke_InitWithRawValue\w*\(([^;]*)\);");
        Assert.True(call.Success, output);
        Assert.Contains("TypeMetadata.GetTypeMetadataOrThrow<T>().Handle", call.Groups[1].Value);
        Assert.Matches(@"TypeMetadata\.GetTypeMetadataOrThrow<T>\(\)\.Handle, \S*(ProtocolWitnessTable\.|PWT\()", call.Groups[1].Value);
    }

    /// <summary>
    /// Direct mode, an @objc raw-value enum projected as a class (a nested type forces it): Swift
    /// stores it as its raw value, which the ABI JSON does not carry, and its metadata has no enum
    /// value witnesses to build a case from a tag. With no wrapper to construct cases by name, each
    /// case accessor is refused and reported rather than injecting a tag.
    /// </summary>
    [Fact]
    public void Emit_ObjCRawEnumWithoutWrapper_RefusesTheCasesItCannotBuild()
    {
        var database = CreateTypeDatabaseWithString();
        var module = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var declaration = CreateEnumDecl("Mode", module, isFrozen: true);
        declaration.IsObjC = true;
        declaration.RawValueTypeName = "Int";
        declaration.Cases.Add(CreateCase("first"));
        declaration.Cases.Add(CreateCase("third"));
        declaration.Types.Add(CreateEnumDecl("Inner", module, isFrozen: false));
        declaration.Methods.Add(CreateRawValueInitializer(declaration, module));

        var (output, _) = EmitEnum(declaration, database);

        Assert.DoesNotContain("DestructiveInjectEnumTag", output);
        Assert.DoesNotMatch(@"public static Mode (First|Third)\b", output);
        Assert.DoesNotMatch(@"FromRawValue\(\d+\)", output);
        Assert.Contains("an @objc enum is stored as its raw value", output);
    }

    /// <summary>
    /// Direct mode, a frozen enum whose Optional&lt;Self&gt; lowering is not one byte (a payload case,
    /// or a single case): there is no modeled way to read the initializer's result and no wrapper to
    /// return it through memory, so FromRawValue is refused and reported. The cases still bind.
    /// </summary>
    [Fact]
    public void Emit_FrozenRawEnumWithoutWrapper_RefusesFromRawValueItCannotRead()
    {
        var database = CreateTypeDatabase();
        var module = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var declaration = CreateEnumDecl("Stage", module, isFrozen: true);
        declaration.RawValueTypeName = "Double";
        declaration.Cases.Add(CreateCase("early"));
        var payload = CreateCase("payload");
        payload.AssociatedValues.Add(new NamedTypeSpec("Swift.Int"));
        declaration.Cases.Add(payload);
        var initializer = CreateTypedRawValueInitializer(declaration, module, "Swift.Double");
        declaration.Methods.Add(initializer);

        var (output, _) = EmitEnum(declaration, database);

        Assert.DoesNotContain("Stage? FromRawValue(", output);
        Assert.DoesNotContain($"EntryPoint = \"{initializer.MangledName}\"", output);
        Assert.Contains("Unsupported: method 'Stage.FromRawValue'", output);
        Assert.Contains("DestructiveInjectEnumTag", MemberBody(output, "_lazy_early"));
    }

    /// <summary>
    /// Direct mode, text raw value: init(rawValue:) takes a String, which crosses only through the
    /// @_cdecl wrapper direct mode does not compile, so FromRawValue is refused and reported instead
    /// of binding a symbol nothing defines; each case is built from its tag, not through the
    /// case-by-index wrapper.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Emit_StringRawEnumWithoutWrapper_RefusesFromRawValueAndBuildsCasesFromTags(bool isFrozen)
    {
        var database = CreateTypeDatabaseWithString();
        var module = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var declaration = CreateEnumDecl("Label", module, isFrozen);
        declaration.RawValueTypeName = "String";
        declaration.Cases.Add(CreateCase("first"));
        var payload = CreateCase("payload");
        payload.AssociatedValues.Add(new NamedTypeSpec("Swift.Int"));
        declaration.Cases.Add(payload);
        declaration.Methods.Add(CreateStringRawValueInitializer(declaration, module));

        var (output, swift) = EmitEnum(declaration, database);

        Assert.DoesNotContain("SBW_", output);
        Assert.DoesNotContain("SBW_TestModule_Label", swift);
        Assert.DoesNotContain("Label? FromRawValue(", output);
        Assert.Contains("Unsupported: method 'Label.FromRawValue'", output);
        Assert.Contains("DestructiveInjectEnumTag", MemberBody(output, "_lazy_first"));
    }

    /// <summary>The text from <paramref name="marker"/> to the end of its member (the next blank line).</summary>
    private static string MemberBody(string output, string marker)
    {
        var start = output.IndexOf(marker, StringComparison.Ordinal);
        Assert.True(start >= 0, $"'{marker}' is emitted:\n{output}");
        var end = output.IndexOf("\n\n", start, StringComparison.Ordinal);
        return end < 0 ? output[start..] : output[start..end];
    }

    [Fact]
    public void Emit_FrozenNonSimpleBlittableRawEnum_ReadsAPointerOnlyFromTheWrapper()
    {
        // Swift's init(rawValue:) on a frozen payload-free enum returns Optional<Self> in the
        // enum's own lowering (one discriminator byte for two cases), never a pointer. FromRawValue
        // stores what it receives in a SwiftSafeHandle, so it must come from a wrapper that
        // returns a heap copy of the case, not from a direct CallConvSwift import of the init.
        var database = CreateXCFrameworkTypeDatabase();
        var module = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var declaration = CreateEnumDecl("Stage", module, isFrozen: true);
        declaration.RawValueTypeName = "Int";
        declaration.Cases.Add(CreateCase("early"));
        var payload = CreateCase("payload");
        payload.AssociatedValues.Add(new NamedTypeSpec("Swift.Int"));
        declaration.Cases.Add(payload);
        var initializer = CreateRawValueInitializer(declaration, module);
        declaration.Methods.Add(initializer);

        var (output, swift) = EmitEnum(declaration, database);
        var factoryStart = output.IndexOf(" FromRawValue(", StringComparison.Ordinal);
        Assert.True(factoryStart >= 0, output);
        Assert.Contains("SBW_TestModule_Stage_InitWithRawValue", output);
        Assert.DoesNotContain($"EntryPoint = \"{initializer.MangledName}\"", output);
        Assert.Contains("@_cdecl(\"SBW_TestModule_Stage_InitWithRawValue\")", swift);
        Assert.Contains("-> Swift.UnsafeMutableRawPointer?", swift);
        Assert.Contains(".allocate(capacity: 1)", swift);
    }

    [Fact]
    public void Emit_SimpleEnum_EmitsCSharpEnumValueType()
    {
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Direction", moduleDecl, isFrozen: true);
        enumDecl.Cases.Add(CreateCase("north"));
        enumDecl.Cases.Add(CreateCase("south"));

        var (csOutput, _) = EmitEnum(enumDecl, typeDatabase);

        // Simple enums emit as C# enum value types
        Assert.Contains("public enum Direction : int", csOutput);
        Assert.Contains("North = 0,", csOutput);
        Assert.Contains("South = 1,", csOutput);
        // Should NOT contain class-based emission
        Assert.DoesNotContain("unsafe class Direction", csOutput);
        Assert.DoesNotContain("SwiftSafeHandle", csOutput);
    }

    [Fact]
    public void Emit_RawRepresentableIntEnum_EmitsCSharpEnumValueType()
    {
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Status", moduleDecl, isFrozen: true);
        enumDecl.RawValueTypeName = "Int";
        enumDecl.Cases.Add(CreateCase("ok"));
        enumDecl.Cases.Add(CreateCase("error"));
        enumDecl.Methods.Add(CreateRawValueInitializer(enumDecl, moduleDecl));

        var (csOutput, _) = EmitEnum(enumDecl, typeDatabase);

        // Int-raw-value enums qualify as simple enums → C# enum value type
        // Swift "Int" maps to C# "long" for enum underlying types (matching 64-bit ABI)
        Assert.Contains("public enum Status : long", csOutput);
        Assert.Contains("Ok = 0,", csOutput);
        Assert.Contains("Error = 1,", csOutput);
        // Should NOT contain class-based emission (the only class is the helpers' extensions class)
        Assert.DoesNotMatch(@"class Status\b", csOutput);
        Assert.DoesNotContain("SwiftSafeHandle", csOutput);
    }

    [Fact]
    public void Emit_StringRawRepresentableEnum_EmitsCSharpEnum()
    {
        // Frozen String-raw-value enums with no methods/properties qualify as simple enums
        var typeDatabase = CreateTypeDatabaseWithString();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("LogLevel", moduleDecl, isFrozen: true);
        enumDecl.RawValueTypeName = "String";
        enumDecl.Cases.Add(CreateCase("debug"));
        enumDecl.Cases.Add(CreateCase("info"));
        enumDecl.Methods.Add(CreateStringRawValueInitializer(enumDecl, moduleDecl));

        var (csOutput, _) = EmitEnum(enumDecl, typeDatabase);

        // Should be a C# enum with ToRawValue/FromRawValue extensions
        Assert.Contains("public enum LogLevel", csOutput);
        Assert.Contains("FromRawValue", csOutput);
        Assert.Contains("ToRawValue", csOutput);
        Assert.DoesNotContain("public partial class LogLevel", csOutput);
    }

    // The raw-value helpers that call into Swift are public surface with a native symbol, so the API
    // manifest lists each against the entry point it calls; a generator that stops declaring one is
    // then a removal the manifest gate sees.
    [Theory]
    [InlineData("caseTag", "ShadeExtensions.ToRawValue(this Shade)", "ShadeExtensions.FromRawValue(long)", "SBW_TestModule_Shade_FromRawValue")]
    [InlineData("stringCaseIdentity", "ShadeExtensions.ToRawValue(this Shade)", "ShadeExtensions.FromRawValue(string)", "SBW_TestModule_Shade_FromRawValue")]
    [InlineData("classShaped", null, "Shade.FromRawValue(string)", "SBW_TestModule_Shade_InitWithRawValue")]
    public void Emit_RawValueHelpersThatCallSwift_AreListedInTheApiManifest(string shape, string? toKey, string fromKey, string fromSymbol)
    {
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Shade", moduleDecl, isFrozen: shape != "classShaped");
        enumDecl.RawValueTypeName = shape == "caseTag" ? "Int" : "String";
        enumDecl.Cases.Add(CreateCase("light"));
        enumDecl.Cases.Add(CreateCase("dark"));
        enumDecl.Methods.Add(shape == "caseTag"
            ? CreateRawValueInitializer(enumDecl, moduleDecl)
            : CreateStringRawValueInitializer(enumDecl, moduleDecl));
        var typeDatabase = shape == "caseTag" ? CreateXCFrameworkTypeDatabase() : CreateXCFrameworkTypeDatabaseWithString();

        var (csOutput, _, emissionCtx) = EmitEnumWithContext(enumDecl, typeDatabase);

        var helpers = emissionCtx.ApiManifestEntries.Where(e => e.Key.Contains("RawValue(", StringComparison.Ordinal)).ToList();
        Assert.Contains(helpers, e => e.Key == fromKey && e.Value == fromSymbol);
        if (toKey is not null)
            Assert.Contains(helpers, e => e.Key == toKey);
        Assert.All(helpers, e => Assert.Contains($"EntryPoint = \"{e.Value}\"", csOutput));
    }

    [Fact]
    public void Emit_ClassShapedRawRepresentableEnum_ListsCaseByIndexAccessorsInTheApiManifest()
    {
        // The case accessors of a class-shaped raw-value enum are public surface bound to the
        // CaseByIndex wrapper, so the manifest lists each one against that symbol like any property.
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Shade", moduleDecl, isFrozen: false);
        enumDecl.RawValueTypeName = "String";
        enumDecl.Cases.Add(CreateCase("light"));
        enumDecl.Cases.Add(CreateCase("dark"));
        enumDecl.Methods.Add(CreateStringRawValueInitializer(enumDecl, moduleDecl));

        var (csOutput, _, emissionCtx) = EmitEnumWithContext(enumDecl, CreateXCFrameworkTypeDatabaseWithString());

        Assert.Contains("EntryPoint = \"SBW_TestModule_Shade_CaseByIndex\"", csOutput);
        Assert.Contains(emissionCtx.ApiManifestEntries, e => e.Key == "Shade.Light" && e.Value == "SBW_TestModule_Shade_CaseByIndex");
        Assert.Contains(emissionCtx.ApiManifestEntries, e => e.Key == "Shade.Dark" && e.Value == "SBW_TestModule_Shade_CaseByIndex");
    }

    [Fact]
    public void Emit_ClassShapedRawRepresentableEnum_EmitsWrapperBackedRawValueSurface()
    {
        // Control for the module-internal case below: the same shape with a public enum keeps its
        // RawRepresentable surface, and that surface is backed by @_cdecl wrapper entry points.
        var typeDatabase = CreateXCFrameworkTypeDatabaseWithString();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("LogLevel", moduleDecl, isFrozen: false);
        enumDecl.RawValueTypeName = "String";
        enumDecl.Cases.Add(CreateCase("debug"));
        enumDecl.Cases.Add(CreateCase("info"));
        enumDecl.Methods.Add(CreateStringRawValueInitializer(enumDecl, moduleDecl));

        var (csOutput, swiftOutput) = EmitEnum(enumDecl, typeDatabase);

        Assert.Contains("FromRawValue", csOutput);
        Assert.Contains("SBW_TestModule_LogLevel_InitWithRawValue", csOutput);
        Assert.Contains("SBW_TestModule_LogLevel_CaseByIndex", csOutput);
        // Every entry point the C# side claims is defined by Swift source this run produced.
        Assert.Contains("SBW_TestModule_LogLevel_InitWithRawValue", swiftOutput);
        Assert.Contains("SBW_TestModule_LogLevel_CaseByIndex", swiftOutput);
    }

    [Fact]
    public void Emit_ModuleInternalRawRepresentableEnum_TombstonesSurfaceInsteadOfDanglingPInvoke()
    {
        // A module-internal enum's Swift wrapper source is suppressed (the wrapper module compiles
        // separately and cannot name a non-public type), so the RawRepresentable surface — which is
        // built entirely on @_cdecl wrappers — has nothing to call. Planning it anyway ships public
        // API that can only throw EntryPointNotFoundException, so the surface is dropped honestly
        // and reported as skipped instead.
        var typeDatabase = CreateTypeDatabaseWithString();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("LogLevel", moduleDecl, isFrozen: false);
        enumDecl.IsModuleInternal = true;
        enumDecl.RawValueTypeName = "String";
        enumDecl.Cases.Add(CreateCase("debug"));
        enumDecl.Cases.Add(CreateCase("info"));
        enumDecl.Methods.Add(CreateStringRawValueInitializer(enumDecl, moduleDecl));

        var (csOutput, swiftOutput) = EmitEnum(enumDecl, typeDatabase);

        // No C# extern may name a wrapper symbol the suppressed Swift plane never defines.
        Assert.DoesNotContain("SBW_TestModule_LogLevel_InitWithRawValue", csOutput);
        Assert.DoesNotContain("SBW_TestModule_LogLevel_CaseByIndex", csOutput);
        Assert.DoesNotContain("public static LogLevel FromRawValue", csOutput);
        // The wrapper plane really is empty for this enum, so there was nothing to call.
        Assert.DoesNotContain("SBW_TestModule_LogLevel", swiftOutput);
        // The dropped members are accounted for in the emitted source rather than silently missing.
        Assert.Contains("Unsupported: method 'LogLevel.FromRawValue'", csOutput);
        Assert.Contains("Unsupported: property 'LogLevel.Debug'", csOutput);
        Assert.Contains("Unsupported: property 'LogLevel.Info'", csOutput);
    }

    [Fact]
    public void Emit_NonFrozenSimpleEnum_EmitsCSharpEnum()
    {
        // Step 3b: non-frozen no-payload enums are now emitted as C# enum value types
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Status", moduleDecl, isFrozen: false);
        enumDecl.Cases.Add(CreateCase("active"));
        enumDecl.Cases.Add(CreateCase("inactive"));

        var (csOutput, _) = EmitEnum(enumDecl, typeDatabase);

        Assert.Contains("public enum Status : int", csOutput);
        // Not @frozen: the constants are keyed by case name (EnumDecl.HasNameKeyedCaseValues).
        Assert.Contains($"Active = {EnumDecl.NameKeyedCaseId("active")},", csOutput);
        Assert.Contains($"Inactive = {EnumDecl.NameKeyedCaseId("inactive")},", csOutput);
        Assert.DoesNotMatch(@"class Status\b", csOutput);
        Assert.DoesNotContain("SwiftSafeHandle", csOutput);
    }

    [Fact]
    public void Emit_ComplexEnum_ProjectsTagAndRootsItWhileDisposingThePayload()
    {
        // Non-frozen enums WITH associated values stay class-based
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Result", moduleDecl, isFrozen: false);
        var successCase = CreateCase("success");
        successCase.AssociatedValues.Add(new NamedTypeSpec("Swift.Int"));
        enumDecl.Cases.Add(successCase);
        enumDecl.Cases.Add(CreateCase("failure"));

        var (csOutput, _) = EmitEnum(enumDecl, typeDatabase);

        Assert.Contains("class Result", csOutput);
        Assert.DoesNotContain("public enum Result", csOutput);
        // Finding 56b: no wrapper ~Result() finalizer — the _payload SwiftSafeHandle is itself a
        // CriticalFinalizerObject whose own finalizer releases the Swift value. A second finalizer
        // would only double the GC work. Dispose still guards cached singletons, forwards to the
        // payload, and suppresses — matching the struct/class-wrapper pattern.
        Assert.DoesNotContain("~Result()", csOutput);
        Assert.Contains("if (_isCachedSingleton) return;", csOutput);
        Assert.Contains("_payload.Dispose();", csOutput);
        Assert.Contains("GC.SuppressFinalize(this);", csOutput);

        Assert.Contains("public CaseTag Tag", csOutput);
        Assert.DoesNotContain("TagValue", csOutput);

        Assert.Contains("DynamicDependency(\"Tag\")", csOutput);
    }

    private static Dictionary<string, uint> CaseTagValues(string csOutput)
    {
        var body = Regex.Match(csOutput, @"public enum CaseTag : uint\s*\{(?<body>[^}]*)\}").Groups["body"].Value;
        return Regex.Matches(body, @"(?<name>\w+) = (?<value>\d+),")
            .ToDictionary(m => m.Groups["name"].Value, m => uint.Parse(m.Groups["value"].Value, System.Globalization.CultureInfo.InvariantCulture));
    }

    private static EnumDecl PaintEnum(bool isFrozen, bool newerSdk)
    {
        // `newerSdk` inserts a payload case before every case and a no-payload case in the middle,
        // as a newer SDK of a resilient enum may: every later case's Swift tag moves.
        var enumDecl = CreateEnumDecl("Paint", EmitterTestHelpers.CreateEmptyModule("TestModule"), isFrozen);
        EnumCaseDecl Payload(string name)
        {
            var c = CreateCase(name);
            c.AssociatedValues.Add(new NamedTypeSpec("Swift.Int"));
            return c;
        }
        if (newerSdk)
            enumDecl.Cases.Add(Payload("gradient"));
        enumDecl.Cases.Add(Payload("solid"));
        enumDecl.Cases.Add(CreateCase("clear"));
        if (newerSdk)
            enumDecl.Cases.Add(CreateCase("insertedClear"));
        enumDecl.Cases.Add(CreateCase("lateClear"));
        return enumDecl;
    }

    // Swift.Runtime.SwiftEnumCaseMap.UnknownCase, which no case may take.
    private const uint SwiftEnumCaseMapUnknown = uint.MaxValue;

    [Fact]
    public void Emit_NonFrozenEnum_PreservesStableCaseIdsAndUsesTheLoadedLibrarysTags()
    {
        var enumDecl = PaintEnum(isFrozen: false, newerSdk: true);
        var (csOutput, _) = EmitEnum(enumDecl, CreateTypeDatabase());

        // Bindings compiled against an older SDK carry literal CaseTag values. An SDK that
        // inserts cases must preserve those values for bindings running with the newer library.
        var older = CaseTagValues(EmitEnum(PaintEnum(isFrozen: false, newerSdk: false), CreateTypeDatabase()).Item1);
        var newer = CaseTagValues(csOutput);
        Assert.Equal(["Clear", "LateClear", "Solid"], older.Keys.Order(StringComparer.Ordinal));
        foreach (var (name, value) in older)
            Assert.Equal(value, newer[name]);
        Assert.Equal(newer.Count, newer.Values.Distinct().Count());
        Assert.DoesNotContain(SwiftEnumCaseMapUnknown, newer.Values);

        // One map holding every case's "enum case" symbol, identity and declaration tag, in case order.
        var map = Regex.Match(csOutput, @"SwiftEnumCaseMap _swiftCaseTagMap => _swiftCaseTagMapValue \?\?= new\((?<args>.*?)\);", RegexOptions.Singleline).Groups["args"].Value;
        Assert.NotEmpty(map);
        foreach (var c in enumDecl.Cases)
        {
            Assert.Contains($"\"{c.MangledName}WC\"", map);
            Assert.Contains($"{enumDecl.GetCaseId(c)}u", map);
        }
        Assert.Contains("new uint[] { 0u, 1u, 2u, 3u, 4u }", map.Replace("\n", " ").Replace("  ", " "));

        // The discriminator translates the witness tag, and a no-payload case injects the library's
        // tag, resolved before any memory is allocated.
        Assert.Contains("return (CaseTag)_swiftCaseTagMap.ToCaseId(metadata.ValueWitnessTable->GetEnumTag(payload, metadata));", csOutput);
        Assert.DoesNotContain("return (CaseTag)metadata.ValueWitnessTable->GetEnumTag", csOutput);
        var lateClear = enumDecl.Cases.Single(c => c.Name == "lateClear");
        var inject = Regex.Match(csOutput, $@"var tag = _swiftCaseTagMap\.ToTag\({enumDecl.GetCaseId(lateClear)}u\);\s*IntPtr buffer = \(IntPtr\)NativeMemory\.Alloc\(metadata\.Size\);\s*metadata\.ValueWitnessTable->DestructiveInjectEnumTag\(\(void\*\)buffer, tag, metadata\);");
        Assert.True(inject.Success, csOutput);
        Assert.DoesNotContain("DestructiveInjectEnumTag((void*)buffer, (uint)", csOutput);

        // Cached no-payload cases can be initialized before the map declaration. Check
        // the same rendered artifact for nullable warnings at reads of the map.
        var tpa = (string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!;
        var references = tpa.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Append(Path.Combine(AppContext.BaseDirectory, "Swift.Runtime.dll"))
            .Distinct()
            .Select(path => Microsoft.CodeAnalysis.MetadataReference.CreateFromFile(path));
        var compilation = CSharpCompilation.Create("CaseTagMapNullability",
            [CSharpSyntaxTree.ParseText("#nullable enable\n" + csOutput)], references,
            new CSharpCompilationOptions(Microsoft.CodeAnalysis.OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true,
                nullableContextOptions: Microsoft.CodeAnalysis.NullableContextOptions.Enable));
        var nullable = compilation.GetDiagnostics()
            .Where(d => d.Id.StartsWith("CS86", StringComparison.Ordinal) && d.GetMessage().Length > 0
                && d.Location.SourceTree!.GetText().ToString(d.Location.SourceSpan).Contains("_swiftCaseTagMap", StringComparison.Ordinal))
            .Select(d => d.ToString())
            .ToList();
        Assert.True(csOutput.Contains("_swiftCaseTagMap.ToTag(", StringComparison.Ordinal), csOutput);
        Assert.Empty(nullable);
    }

    [Fact]
    public void Emit_FrozenEnum_KeepsTheSwiftTagAsTheCaseTagValue()
    {
        // A @frozen enum's tag order is its ABI: payload cases first, then no-payload cases.
        var (csOutput, _) = EmitEnum(PaintEnum(isFrozen: true, newerSdk: true), CreateTypeDatabase());
        var values = CaseTagValues(csOutput);
        Assert.Equal(0u, values["Gradient"]);
        Assert.Equal(1u, values["Solid"]);
        Assert.Equal(2u, values["Clear"]);
        Assert.Equal(3u, values["InsertedClear"]);
        Assert.Equal(4u, values["LateClear"]);
        Assert.DoesNotContain("_swiftCaseTagMap", csOutput);
        Assert.Contains("return (CaseTag)metadata.ValueWitnessTable->GetEnumTag(payload, metadata);", csOutput);
        Assert.Contains("DestructiveInjectEnumTag((void*)buffer, tag, metadata)", csOutput);
        Assert.Contains("var tag = (uint)4;", csOutput);
    }

    [Fact]
    public void CaseIds_DoNotDependOnCaseOrder_AndACaseWithoutASymbolKeepsDeclarationTags()
    {
        var a = PaintEnum(isFrozen: false, newerSdk: true);
        var b = PaintEnum(isFrozen: false, newerSdk: true);
        b.Cases.Reverse();
        foreach (var c in a.Cases)
            Assert.Equal(a.GetCaseId(c), b.GetCaseId(b.Cases.Single(x => x.Name == c.Name)));
        Assert.True(a.HasNameKeyedCaseIds);
        // 31-bit FNV-1a of "solid"; the multi-toolchain package gate's M7 control computes the same value.
        Assert.Equal(826309364u, a.GetCaseId(a.Cases.Single(c => c.Name == "solid")));

        // Without every case's symbol the binding cannot translate tags, so it keeps the Swift tags.
        var unsymbolled = PaintEnum(isFrozen: false, newerSdk: false);
        unsymbolled.Cases[1].MangledName = "";
        Assert.False(unsymbolled.HasNameKeyedCaseIds);
        Assert.Equal((uint)unsymbolled.GetCaseTag(unsymbolled.Cases[2]), unsymbolled.GetCaseId(unsymbolled.Cases[2]));
    }

    // Case names whose 31-bit FNV-1a values collide (711086688), and one whose value is the next
    // integer: the earlier rule took the next free value in name order, so adding `atfef` beside the
    // colliding pair moved `yicrz` from 711086689 to 711086690.
    private static readonly string[] CollidingCaseNames = ["gtbxl", "yicrz"];
    private const string NameHashingToTheProbedValue = "atfef";

    private static EnumDecl CasesEnum(bool isFrozen, params string[] names)
    {
        var enumDecl = CreateEnumDecl("Mode", EmitterTestHelpers.CreateEmptyModule("TestModule"), isFrozen);
        foreach (var name in names)
        {
            var c = CreateCase(name);
            c.MangledName = $"$s10TestModule4ModeO{name.Length}{name}yA2CmF";
            enumDecl.Cases.Add(c);
        }
        return enumDecl;
    }

    private static Dictionary<string, uint> NameKeyedIds(EnumDecl enumDecl)
        => enumDecl.Cases.ToDictionary(c => c.Name, c => enumDecl.GetCaseId(c));

    [Fact]
    public void CaseIds_ACaseAddedBesideACollisionKeepsEveryExistingValue()
    {
        Assert.Equal(EnumDecl.NameKeyedCaseId(CollidingCaseNames[0]), EnumDecl.NameKeyedCaseId(CollidingCaseNames[1]));
        Assert.Equal(EnumDecl.NameKeyedCaseId(CollidingCaseNames[0]) + 1, EnumDecl.NameKeyedCaseId(NameHashingToTheProbedValue));

        // A payload case makes the enum class-projected (CaseTag); the rule is the same for plain enums.
        var older = CasesEnum(false, "plain", CollidingCaseNames[0], CollidingCaseNames[1]);
        older.Cases[0].AssociatedValues.Add(new NamedTypeSpec("Swift.Int"));
        var newer = CasesEnum(false, "plain", NameHashingToTheProbedValue, CollidingCaseNames[0], CollidingCaseNames[1]);
        newer.Cases[0].AssociatedValues.Add(new NamedTypeSpec("Swift.Int"));
        Assert.True(older.HasNameKeyedCaseIds);

        var before = NameKeyedIds(older);
        var after = NameKeyedIds(newer);
        foreach (var (name, id) in before)
            Assert.Equal(id, after[name]);
        Assert.Equal(EnumDecl.NameKeyedCaseId(NameHashingToTheProbedValue), after[NameHashingToTheProbedValue]);
        Assert.Equal(after.Count, after.Values.Distinct().Count());
    }

    [Fact]
    public void CaseIds_ANameHashingToZeroTakesAnotherValue_SoDefaultNamesNoCase()
    {
        const string hashesToZero = "rdklaij";
        Assert.Equal(0u, EnumDecl.NameKeyedCaseId(hashesToZero));

        var ids = NameKeyedIds(CasesEnum(false, hashesToZero, "plain"));
        Assert.NotEqual(0u, ids[hashesToZero]);
        Assert.Equal(EnumDecl.NameKeyedCaseId("plain"), ids["plain"]);
        Assert.Equal(ids, NameKeyedIds(CasesEnum(false, "plain", "added", hashesToZero)).Where(p => p.Key != "added").ToDictionary());
    }

    [Fact]
    public void CaseIds_CollidingNamesTakeValuesNoCaseNameHashesTo_WhateverTheCaseOrder()
    {
        var a = CasesEnum(false, CollidingCaseNames[0], "plain", CollidingCaseNames[1]);
        var b = CasesEnum(false, CollidingCaseNames[1], CollidingCaseNames[0], "plain");
        var ids = NameKeyedIds(a);
        Assert.Equal(ids, NameKeyedIds(b));
        var bases = a.Cases.Select(c => EnumDecl.NameKeyedCaseId(c.Name)).ToHashSet();
        foreach (var name in CollidingCaseNames)
        {
            Assert.DoesNotContain(ids[name], bases);
            Assert.True(ids[name] <= 0x7FFF_FFFFu);
        }
        Assert.NotEqual(ids[CollidingCaseNames[0]], ids[CollidingCaseNames[1]]);
        // A name nothing collides with keeps its own hash.
        Assert.Equal(EnumDecl.NameKeyedCaseId("plain"), ids["plain"]);
    }

    // Cases sharing a Swift base name, told apart by labels (`rect(width:)`, `rect(height:)`). Swift
    // mangles a case by base name and payload types, so two such cases with one payload type share
    // a mangled name.
    private static EnumDecl SameBaseNameEnum(bool isFrozen, bool samePayloadType)
    {
        var enumDecl = CreateEnumDecl("Shape", EmitterTestHelpers.CreateEmptyModule("TestModule"), isFrozen);
        EnumCaseDecl Payload(string name, string label, string type, string mangled)
        {
            var c = CreateCase(name);
            c.MangledName = mangled;
            c.AssociatedValues.Add(new NamedTypeSpec(type) { TypeLabel = label });
            return c;
        }
        enumDecl.Cases.Add(Payload("rect", "width", "Swift.Int", "$s10TestModule5ShapeO4rectyACSi_tcACmF"));
        enumDecl.Cases.Add(samePayloadType
            ? Payload("rect", "height", "Swift.Int", "$s10TestModule5ShapeO4rectyACSi_tcACmF")
            : Payload("rect", "height", "Swift.String", "$s10TestModule5ShapeO4rectyACSS_tcACmF"));
        enumDecl.Cases.Add(Payload("square", "side", "Swift.Int", "$s10TestModule5ShapeO6squareyACSi_tcACmF"));
        enumDecl.Cases.Add(CreateCase("none"));
        return enumDecl;
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public void Emit_SameBaseNameCases_EachGetItsOwnFactoryReaderTagAndWrapper(bool isFrozen, bool samePayloadType)
    {
        var (csOutput, swiftOutput) = EmitEnum(SameBaseNameEnum(isFrozen, samePayloadType), CreateXCFrameworkTypeDatabaseWithString());

        var tags = CaseTagValues(csOutput);
        Assert.Contains("RectWidth", tags.Keys);
        Assert.Contains("RectHeight", tags.Keys);
        Assert.Equal(tags.Count, tags.Values.Distinct().Count());
        foreach (var member in new[] { "Shape RectWidth(", "Shape RectHeight(", "bool TryGetRectWidth(", "bool TryGetRectHeight(" })
            Assert.Contains(member, csOutput);

        // One wrapper per case, each building its own case, and each factory calling its own.
        var entryPoints = Regex.Matches(csOutput, @"EntryPoint = ""(?<s>SBW_TestModule_Shape_rect_\w+)""").Select(m => m.Groups["s"].Value).ToList();
        Assert.Equal(2, entryPoints.Distinct().Count());
        Assert.Contains(".rect(width: ", swiftOutput);
        Assert.Contains(".rect(height: ", swiftOutput);
        foreach (var entryPoint in entryPoints)
            Assert.Contains($"@_cdecl(\"{entryPoint}\")", swiftOutput);
        Assert.DoesNotContain("AmbiguousEnumCaseSymbol", csOutput);
    }

    [Fact]
    public void Emit_ResilientCasesSharingAMangledName_AreDeclinedAndLeftOutOfTheTagMap()
    {
        // A non-frozen enum exports one "enum case" global per mangled name, so `rect(width: Int)` and
        // `rect(height: Int)` have one tag between them, and a client outside the module builds the
        // same case for either. Neither may be built or reported; the rest of the enum binds.
        var enumDecl = SameBaseNameEnum(isFrozen: false, samePayloadType: true);
        Assert.True(enumDecl.HasAmbiguousCaseSymbol(enumDecl.Cases[0]));
        Assert.False(enumDecl.HasAmbiguousCaseSymbol(enumDecl.Cases[2]));
        var (csOutput, swiftOutput) = EmitEnum(enumDecl, CreateXCFrameworkTypeDatabaseWithString());

        var tags = CaseTagValues(csOutput);
        Assert.Equal(["None", "Square"], tags.Keys.Order(StringComparer.Ordinal));
        Assert.DoesNotContain("Shape RectWidth(", csOutput);
        Assert.DoesNotContain("TryGetRect", csOutput);
        Assert.DoesNotContain(".rect(", swiftOutput);
        Assert.Matches(@"Unsupported: method '(Shape\.)?RectWidth' — enum cases differ only by labels", csOutput);
        Assert.Matches(@"Unsupported: method '(Shape\.)?RectHeight' — enum cases differ only by labels", csOutput);
        Assert.Contains("Shape Square(", csOutput);

        var map = Regex.Match(csOutput, @"_swiftCaseTagMapValue \?\?= new\((?<args>.*?)\);", RegexOptions.Singleline).Groups["args"].Value;
        Assert.DoesNotContain("rectyACSi_tcACmFWC", map);
        Assert.Contains("squareyACSi_tcACmFWC", map);
    }

    [Fact]
    public void CaseSymbolIdentity_ChangesOnlyForCasesSharingAMangledName()
    {
        var shared = SameBaseNameEnum(isFrozen: true, samePayloadType: true);
        Assert.NotEqual(
            EnumCaseWrapperEmitter.GetCaseSymbolIdentity(shared, shared.Cases[0]),
            EnumCaseWrapperEmitter.GetCaseSymbolIdentity(shared, shared.Cases[1]));
        // Every other case keeps the wrapper symbol it has always had.
        Assert.Equal(shared.Cases[2].MangledName, EnumCaseWrapperEmitter.GetCaseSymbolIdentity(shared, shared.Cases[2]));
        var distinct = SameBaseNameEnum(isFrozen: true, samePayloadType: false);
        Assert.Equal(distinct.Cases[0].MangledName, EnumCaseWrapperEmitter.GetCaseSymbolIdentity(distinct, distinct.Cases[0]));
    }

    private static Dictionary<string, long> SimpleEnumValues(string csOutput, string enumName)
    {
        var body = Regex.Match(csOutput, $@"public enum {enumName} : \w+\s*\{{(?<body>[^}}]*)\}}").Groups["body"].Value;
        return Regex.Matches(body, @"(?<name>\w+) = (?<value>-?\d+),")
            .ToDictionary(m => m.Groups["name"].Value, m => long.Parse(m.Groups["value"].Value, System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public void Emit_NonFrozenSimpleEnum_ValuesAreKeyedByCaseName_AndTheWrapperSwitchUsesThem()
    {
        // A newer SDK inserts a case before `late`: a library compiled against the older copy holds
        // Mode.Late as a literal, so its value must not depend on the cases around it.
        var older = SimpleEnumValues(EmitEnum(CasesEnum(false, "first", "late"), CreateTypeDatabase()).Item1, "Mode");
        var (csOutput, swiftOutput) = EmitEnum(CasesEnum(false, "first", "inserted", "late"), CreateTypeDatabase());
        var newer = SimpleEnumValues(csOutput, "Mode");
        Assert.Equal(["First", "Late"], older.Keys.Order(StringComparer.Ordinal));
        foreach (var (name, value) in older)
            Assert.Equal(value, newer[name]);
        Assert.Equal(EnumDecl.NameKeyedCaseId("late"), (uint)newer["Late"]);
        Assert.Equal(EnumDecl.NameKeyedCaseId("inserted"), (uint)newer["Inserted"]);
        Assert.Contains("identifies its Swift case by name", csOutput);

        // The wrapper maps each constant to its case and back by name, and keeps the unnamed values of
        // unknown cases above every 31-bit constant.
        Assert.Contains($"case {EnumDecl.NameKeyedCaseId("late")}: return .late as", swiftOutput);
        Assert.Contains($"case .late: return {EnumDecl.NameKeyedCaseId("late")}", swiftOutput);
        Assert.Contains("slots: 2147483648", swiftOutput);
        Assert.DoesNotContain("slots: 3,", swiftOutput);
    }

    [Theory]
    [InlineData(true, null, false)]   // @frozen: the case order is the ABI
    [InlineData(false, "UInt8", false)] // 8-bit: a name-derived value does not fit
    [InlineData(false, "Int16", false)] // 16-bit
    [InlineData(false, "Int", false)]   // @objc Int: crosses as its raw value
    [InlineData(false, "UInt32", true)]
    [InlineData(false, "Int", true)]    // non-@objc Int: crosses by case identity
    [InlineData(false, null, true)]
    public void SimpleEnum_NameKeyedValues_OnlyForNonFrozenCaseIdentityEnumsOfAtLeast32Bits(bool isFrozen, string? rawType, bool expected)
    {
        var enumDecl = CasesEnum(isFrozen, "first", "second", "third");
        enumDecl.RawValueTypeName = rawType;
        // The @objc row is the only one whose raw type is "Int" and that expects declaration order.
        enumDecl.IsObjC = rawType == "Int" && !expected;
        Assert.Equal(expected, enumDecl.HasNameKeyedCaseValues);
        var values = enumDecl.Cases.Select(enumDecl.GetCaseMarshalScalar).ToList();
        if (expected)
            Assert.Equal(enumDecl.Cases.Select(c => (long)EnumDecl.NameKeyedCaseId(c.Name)), values);
        else
            Assert.Equal([0L, 1L, 2L], values);
    }

    [Fact]
    public void Emit_CaselessEnumWithOnlyNestedTypes_IsAStaticClass()
    {
        // RealityFoundation's `Audio` holds only nested types in one SDK and gains a static member in
        // the next, which has always made it a static class: the member-less copy must be one too, so
        // both copies give the nested types the same CLR name (`Audio+Mode`).
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var audio = CreateEnumDecl("Audio", moduleDecl, isFrozen: false);
        var mode = CreateEnumDecl("Mode", moduleDecl, isFrozen: false);
        mode.SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.Audio.Mode");
        mode.ParentDecl = audio;
        mode.Cases.Add(CreateCase("spatial"));
        mode.Cases.Add(CreateCase("ambient"));
        audio.Types.Add(mode);

        var (csOutput, _) = EmitEnum(audio, CreateTypeDatabase());
        Assert.Contains("public static partial class Audio", csOutput);
        Assert.DoesNotContain("namespace Audio", csOutput);
        var classStart = csOutput.IndexOf("public static partial class Audio", StringComparison.Ordinal);
        Assert.True(csOutput.IndexOf("public enum Mode", StringComparison.Ordinal) > classStart, csOutput);
    }

    [Fact]
    public void Emit_EnumNamedTag_RenamesAndRootsTheDiscriminatorToAvoidCS0542()
    {
        // A Swift enum literally named `Tag` lowers to a C# class
        // named `Tag`. The case-discriminator property is normally also named `Tag`, which is
        // illegal on a type of the same name (CS0542: a member cannot share the name of its
        // enclosing type). The discriminator must be renamed deterministically, and every reader
        // (the TryGet case guard) must reference the renamed property.
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Tag", moduleDecl, isFrozen: false);
        var customCase = CreateCase("custom");
        customCase.AssociatedValues.Add(new NamedTypeSpec("Swift.Int"));
        enumDecl.Cases.Add(customCase);
        enumDecl.Cases.Add(CreateCase("none"));

        var (csOutput, _) = EmitEnum(enumDecl, typeDatabase);

        Assert.Contains("class Tag", csOutput);
        // Discriminator property renamed away from the enclosing type name. "public CaseTag Tag"
        // is a prefix of "public CaseTag TagValue", so this Contains is satisfiable only after the
        // rename (the pre-fix output emitted the bare "public CaseTag Tag").
        Assert.Contains("public CaseTag TagValue", csOutput);
        // The TryGet case guard reads the renamed property, never the bare `Tag`.
        Assert.Contains("TagValue != CaseTag.", csOutput);
        Assert.DoesNotContain("(Tag != CaseTag", csOutput);

        Assert.Contains("DynamicDependency(\"TagValue\")", csOutput);
        Assert.DoesNotContain("DynamicDependency(\"Tag\")", csOutput);
    }

    [Fact]
    public void GetTagPropertyName_EnumNotNamedTag_ReturnsTag()
    {
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Result", moduleDecl, isFrozen: false);
        enumDecl.Cases.Add(CreateCase("success"));

        Assert.Equal("Tag", EnumHandler.GetTagPropertyName(enumDecl, "Result", null));
    }

    [Fact]
    public void GetTagPropertyName_EnumNamedTag_ReturnsTagValue()
    {
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Tag", moduleDecl, isFrozen: false);
        enumDecl.Cases.Add(CreateCase("custom"));

        Assert.Equal("TagValue", EnumHandler.GetTagPropertyName(enumDecl, "Tag", null));
    }

    [Fact]
    public void GetTagPropertyName_EnumNamedTag_Generic_StripsGenericListBeforeCompare()
    {
        // typeNameWithGenerics carries the generic parameter list (e.g. "Tag<T0>"); the simple
        // name comparison must strip it, otherwise a generic enum named `Tag` would escape the
        // rename and re-introduce CS0542.
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Tag", moduleDecl, isFrozen: false);
        enumDecl.Cases.Add(CreateCase("custom"));

        Assert.Equal("TagValue", EnumHandler.GetTagPropertyName(enumDecl, "Tag<T0>", null));
    }

    [Fact]
    public void GetTagPropertyName_EnumNamedTag_WithTagValueCase_DeterministicallyDodgesToTag2()
    {
        // Collision arm: if a case PascalCases to `TagValue` (the default fallback), the
        // discriminator must dodge it deterministically rather than colliding with the emitted
        // case-factory member of the same name.
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Tag", moduleDecl, isFrozen: false);
        enumDecl.Cases.Add(CreateCase("tagValue")); // GetCaseName -> "TagValue"

        Assert.Equal("Tag2", EnumHandler.GetTagPropertyName(enumDecl, "Tag", null));
    }

    [Fact]
    public void EnumNamedTag_WithACaseNamedLikeTheEnum_KeepsTheShippedDiscriminatorName()
    {
        // `enum tag { case tag(Int32); case none }` projects as class `Tag`. Its `tag` case, newly
        // bound under a member-side rename (CS0542), must not take `TagValue`: the discriminator
        // has shipped under that name, and the two would be a CS0102 duplicate.
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Tag", moduleDecl, isFrozen: false);
        enumDecl.Cases.Add(CreateCase("tag"));
        enumDecl.Cases.Add(CreateCase("none"));
        var renames = NameProvider.ComputePropertyRenames(enumDecl, new TypeDatabase());

        Assert.Equal("TagValue", EnumHandler.GetTagPropertyName(enumDecl, "Tag", null, propertyRenames: renames));
        Assert.NotEqual("TagValue", renames["Tag"]);
    }

    [Fact]
    public void GetTagPropertyName_EnumNamedTag_WithNestedTagValueType_DodgesToTag2()
    {
        // Collision arm (M1): a nested type whose emitted C# leaf is `TagValue` (the default
        // discriminator fallback) cannot take a Value-suffix rename, so the discriminator must
        // dodge it deterministically — otherwise the nested type and the discriminator both claim
        // `TagValue` (CS0102). The nested type is reserved via GetEmittedNestedTypeLeafName, which
        // requires the TypeDatabase overload.
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Tag", moduleDecl, isFrozen: false);
        enumDecl.Cases.Add(CreateCase("custom"));
        // Nested type whose leaf PascalCases to exactly the discriminator fallback name.
        enumDecl.Types.Add(CreateEnumDecl("TagValue", moduleDecl, isFrozen: false));

        Assert.Equal("Tag2", EnumHandler.GetTagPropertyName(enumDecl, "Tag", null, typeDatabase));
    }

    [Fact]
    public void Emit_EnumNamedTag_WithCollidingTagProperty_RecoversPropertyAwayFromDiscriminator()
    {
        // Collision arm (H1): a Swift enum named `Tag` with an instance property named `tag`. The
        // property projects to `TagValue` (NameProvider's CS0542 containing-type rename), which is
        // exactly the discriminator's renamed name — so BOTH would emit a member `TagValue` (CS0102).
        // The discriminator wins; the property is recovered with the Value-suffix idiom (TagValueValue).
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Tag", moduleDecl, isFrozen: false);
        var customCase = CreateCase("custom");
        customCase.AssociatedValues.Add(new NamedTypeSpec("Swift.Int"));
        enumDecl.Cases.Add(customCase);
        enumDecl.Cases.Add(CreateCase("none"));
        enumDecl.Properties.Add(CreateInstanceIntProperty("tag", enumDecl, moduleDecl));

        var (csOutput, _) = EmitEnum(enumDecl, typeDatabase);

        // Discriminator keeps the renamed name.
        Assert.Contains("public CaseTag TagValue", csOutput);
        // The colliding property is recovered to a distinct member — not a second `TagValue`.
        Assert.Contains("TagValueValue", csOutput);
    }

    /// <summary>
    /// A case spelled like a member the class projection synthesizes (`case payload(Int)` against
    /// the <c>Payload</c> handle) was a CS0102 duplicate that withdrew the whole factory. The case
    /// takes the member-side Value rename; the synthesized member keeps its name.
    /// </summary>
    [Theory]
    [InlineData("payload", true, "SwiftSafeHandle<Holder> Payload =>", "PayloadValue(")]
    [InlineData("caseTag", true, "public enum CaseTag", "CaseTagValue(")]
    [InlineData("tag", true, "public CaseTag Tag", "TagValue(")]
    [InlineData("dispose", false, "public void Dispose()", "Holder DisposeValue =>")]
    [InlineData("payload", false, "SwiftSafeHandle<Holder> Payload =>", "Holder PayloadValue =>")]
    public void Emit_CaseNamedLikeASynthesizedMember_TakesTheValueRename(
        string caseName, bool hasPayload, string synthesizedMember, string renamedCase)
    {
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Holder", moduleDecl, isFrozen: false);
        var colliding = CreateCase(caseName);
        if (hasPayload)
            colliding.AssociatedValues.Add(new NamedTypeSpec("Swift.Int"));
        enumDecl.Cases.Add(colliding);
        var other = CreateCase("other");
        other.AssociatedValues.Add(new NamedTypeSpec("Swift.Int"));
        enumDecl.Cases.Add(other);
        enumDecl.Cases.Add(CreateCase("none"));

        var (csOutput, _) = EmitEnum(enumDecl, typeDatabase);

        Assert.Contains(synthesizedMember, csOutput);
        Assert.Contains(renamedCase, csOutput);
        var pascal = NameProvider.ToPascalCase(caseName);
        Assert.DoesNotMatch($@"public static (unsafe )?Holder {pascal}(\(| =>)", csOutput);
    }

    [Fact]
    public void Emit_EnumPayloadCaseWithIntPayload_EmitsIntConvenienceForwarder()
    {
        // A payload-case factory whose associated value is Swift.Int surfaces the ABI-accurate
        // nint parameter. Every other native-int API gets an int convenience overload via
        // NativeIntOverloadEmitter, but the enum-case factory bypasses that post-processor —
        // so the factory itself emits an additive int forwarder that casts up to nint and
        // delegates to the primary factory. Purely additive; the cast forces the nint overload.
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Outcome", moduleDecl, isFrozen: false);
        var successCase = CreateCase("success");
        successCase.AssociatedValues.Add(new NamedTypeSpec("Swift.Int"));
        enumDecl.Cases.Add(successCase);
        enumDecl.Cases.Add(CreateCase("failure"));

        var (csOutput, _) = EmitEnum(enumDecl, typeDatabase);

        // Primary ABI factory (nint) is still emitted.
        Assert.Contains("public static unsafe Outcome Success(nint ", csOutput);
        // Additive int forwarder delegating to the nint factory. The (nint) cast forces the
        // native-int overload — a bare call would re-bind to this forwarder and recurse.
        Assert.Contains("public static Outcome Success(int ", csOutput);
        Assert.Contains("=> Success((nint)", csOutput);
    }

    [Fact]
    public void Emit_EnumPayloadCaseWithNonNativeIntPayload_EmitsNoForwarder()
    {
        // Control: a Bool payload is not a native-int type, so no int/uint forwarder is emitted —
        // only the primary factory. Guards against the forwarder firing for every payload case.
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Measure", moduleDecl, isFrozen: false);
        var valueCase = CreateCase("exact");
        valueCase.AssociatedValues.Add(new NamedTypeSpec("Swift.Bool"));
        enumDecl.Cases.Add(valueCase);
        enumDecl.Cases.Add(CreateCase("none"));

        var (csOutput, _) = EmitEnum(enumDecl, typeDatabase);

        // The primary factory is still emitted.
        Assert.Contains("public static unsafe Measure Exact(", csOutput);
        // No convenience forwarder — a Bool factory has no narrowable native-int param. The
        // expression-bodied delegation `=> Exact(` is unique to the forwarder.
        Assert.DoesNotContain("=> Exact(", csOutput);
    }

    [Fact]
    public void Emit_NonFrozenSimpleEnum_ProjectsExtensionMembersAndRecordsTheirSwiftDeclarations()
    {
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Status", moduleDecl, isFrozen: false);
        enumDecl.Cases.Add(CreateCase("active"));
        enumDecl.Cases.Add(CreateCase("inactive"));
        enumDecl.Properties.Add(CreateInstanceIntProperty("priority", enumDecl, moduleDecl));
        enumDecl.Properties.Add(CreateStaticIntProperty("count", enumDecl, moduleDecl));
        enumDecl.Methods.Add(CreateStaticMethod("defaultStatus", enumDecl, moduleDecl));

        var (csOutput, swiftOutput, context) = EmitEnumWithContext(enumDecl, typeDatabase);

        Assert.Contains("public enum Status : int", csOutput);
        Assert.DoesNotContain(": ISwiftObject", csOutput);
        var extensions = GetStatusExtensions(csOutput);
        Assert.Contains("GetPriority(this Status self)", GetExtensionMethod(extensions, "GetPriority"));
        Assert.Contains("Count =>", GetExtensionProperty(extensions, "Count"));
        var defaultStatus = GetExtensionMethod(extensions, "DefaultStatus");
        Assert.Contains("DefaultStatus()", defaultStatus);
        Assert.Contains("(Status)PInvoke_DefaultStatus()", defaultStatus);
        Assert.Contains(".defaultStatus()", GetSwiftWrapper(swiftOutput, "_sbw_Status_defaultStatus"));

        // A later SDK may add a case-only sibling, so the extension member must carry the
        // qualified Swift declaration that actually owns it, even when the managed name moves.
        Assert.Equal("var TestModule.Status.priority", context.SwiftMemberDeclarations["StatusExtensions.GetPriority(this Status)"]);
        Assert.Equal("static var TestModule.Status.count", context.SwiftMemberDeclarations["StatusExtensions.Count"]);
    }

    private static ClassDeclarationSyntax GetStatusExtensions(string csOutput) =>
        Assert.Single(CSharpSyntaxTree.ParseText(csOutput).GetRoot().DescendantNodes()
            .OfType<ClassDeclarationSyntax>(), type => type.Identifier.ValueText == "StatusExtensions");

    private static string GetExtensionMethod(ClassDeclarationSyntax extensions, string member) =>
        Assert.Single(extensions.Members.OfType<MethodDeclarationSyntax>(),
            declaration => declaration.Identifier.ValueText == member).ToString();

    private static string GetExtensionProperty(ClassDeclarationSyntax extensions, string member) =>
        Assert.Single(extensions.Members.OfType<PropertyDeclarationSyntax>(),
            declaration => declaration.Identifier.ValueText == member).ToString();

    private static string GetSwiftWrapper(string swiftOutput, string function)
    {
        var wrapper = Regex.Match(swiftOutput,
            @"(?ms)^(?<indent>[ 	]*)public func " + Regex.Escape(function) + @"\(.*?^\k<indent>\}");
        Assert.True(wrapper.Success, $"Expected wrapper {function}");
        return wrapper.Value;
    }

    [Fact]
    public void Emit_NonFrozenEnumWithInstanceProperty_EmitsDangerousAddRefRelease()
    {
        // B18 gate lift: non-simple enum instance property accessors must emit
        // DangerousAddRef/DangerousRelease to pin the _payload SafeHandle during P/Invoke.
        // The Tag property also emits DangerousAddRef, so we verify the property accessor
        // path specifically by checking for 2+ occurrences (Tag + Area) and for SwiftSelf
        // which only appears in the WrapperEmitter.Marshalling property accessor path.
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Shape", moduleDecl, isFrozen: false);
        var circleCase = CreateCase("circle");
        circleCase.AssociatedValues.Add(new NamedTypeSpec("Swift.Double"));
        enumDecl.Cases.Add(circleCase);
        enumDecl.Cases.Add(CreateCase("empty"));
        enumDecl.Properties.Add(CreateInstanceIntProperty("area", enumDecl, moduleDecl));

        var (csOutput, _) = EmitEnum(enumDecl, typeDatabase);

        Assert.Contains("class Shape", csOutput);
        // Tag property emits one DangerousAddRef; the instance property accessor emits another.
        // Count occurrences to ensure BOTH paths emit (not just Tag).
        var addRefCount = csOutput.Split("DangerousAddRef").Length - 1;
        Assert.True(addRefCount >= 2, $"Expected at least 2 DangerousAddRef calls (Tag + Area), got {addRefCount}");
        var releaseCount = csOutput.Split("DangerousRelease").Length - 1;
        Assert.True(releaseCount >= 2, $"Expected at least 2 DangerousRelease calls (Tag + Area), got {releaseCount}");
        // SwiftSelf is unique to the property accessor path (WrapperEmitter.Marshalling),
        // not emitted by the Tag property (EnumHandler.CaseInspection).
        Assert.Contains("SwiftSelf", csOutput);
    }

    /// <summary>
    /// A simple enum's extension members call Swift through wrappers written <c>@MainActor</c> when
    /// the enum or the member is main-actor isolated. The C# member says so as the regular member
    /// paths do: the <c>[SwiftMainActor]</c> marker on the signature and the Debug guard as the
    /// first statement. A <c>nonisolated</c> member of a main-actor enum carries neither.
    /// </summary>
    [Theory]
    [InlineData("instanceMethod", true, false, true)]
    [InlineData("instanceProperty", true, false, true)]
    [InlineData("staticMethod", true, false, true)]
    [InlineData("staticProperty", true, false, true)]
    [InlineData("staticProperty", false, false, false)]
    [InlineData("staticMethod", true, true, false)]
    public void Emit_SimpleEnumMember_SurfacesMainActorIsolationInCSharp(
        string member, bool enumIsMainActor, bool memberIsNonisolated, bool expectMainActor)
    {
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Status", moduleDecl, isFrozen: false);
        enumDecl.IsMainActorIsolated = enumIsMainActor;
        enumDecl.Cases.Add(CreateCase("active"));
        enumDecl.Cases.Add(CreateCase("inactive"));
        string signature;
        switch (member)
        {
            case "instanceMethod":
                var instance = CreateStaticMethod("bump", enumDecl, moduleDecl) with
                {
                    MethodType = MethodType.Instance,
                    MangledName = "$s10TestModule6StatusO4bumpACyF",
                };
                instance.IsNonisolated = memberIsNonisolated;
                enumDecl.Methods.Add(instance);
                signature = "Bump(this Status self";
                break;
            case "instanceProperty":
                var instanceProperty = CreateInstanceIntProperty("priority", enumDecl, moduleDecl);
                instanceProperty.IsNonisolated = memberIsNonisolated;
                enumDecl.Properties.Add(instanceProperty);
                signature = "GetPriority(this Status self)";
                break;
            case "staticMethod":
                var staticMethod = CreateStaticMethod("defaultStatus", enumDecl, moduleDecl);
                staticMethod.IsNonisolated = memberIsNonisolated;
                enumDecl.Methods.Add(staticMethod);
                signature = "Status DefaultStatus(";
                break;
            default:
                var staticProperty = CreateStaticIntProperty("count", enumDecl, moduleDecl);
                staticProperty.IsNonisolated = memberIsNonisolated;
                enumDecl.Properties.Add(staticProperty);
                signature = "int Count";
                break;
        }

        var (csOutput, swiftOutput) = EmitEnum(enumDecl, typeDatabase);

        // The Swift wrapper is isolated off the same decision.
        Assert.Equal(expectMainActor, swiftOutput.Contains("@MainActor"));
        MainActorSurfaceAssertions.AssertCSharpMainActorSurface(csOutput, signature, expectMainActor);
    }

    /// <summary>
    /// A simple enum's extension member floored above its enum (declared, or inferred from the OS
    /// symbol inventory) advertises the floor and refuses a below-floor call before its wrapper
    /// reaches a symbol the OS may lack; a sibling with no floor of its own carries neither.
    /// </summary>
    [Theory]
    [InlineData("instanceMethod", "Bump(this Status self")]
    [InlineData("instanceProperty", "GetPriority(this Status self)")]
    [InlineData("staticMethod", "Status DefaultStatus(")]
    [InlineData("staticProperty", "int Count")]
    public void Emit_SimpleEnumMember_FlooredAboveItsEnum_IsAttributedAndGuarded(string member, string signature)
    {
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Status", moduleDecl, isFrozen: false);
        enumDecl.Cases.Add(CreateCase("active"));
        enumDecl.Cases.Add(CreateCase("inactive"));
        var floor = new List<AvailabilityAnnotation> { new("iOS", "99.0", null, null, false, false, null, null) };
        switch (member)
        {
            case "instanceMethod":
                var instance = CreateStaticMethod("bump", enumDecl, moduleDecl) with
                {
                    MethodType = MethodType.Instance,
                    MangledName = "$s10TestModule6StatusO4bumpACyF",
                };
                instance.AvailabilityAnnotations = floor;
                enumDecl.Methods.Add(instance);
                break;
            case "instanceProperty":
                var instanceProperty = CreateInstanceIntProperty("priority", enumDecl, moduleDecl);
                instanceProperty.AvailabilityAnnotations = floor;
                enumDecl.Properties.Add(instanceProperty);
                break;
            case "staticMethod":
                var staticMethod = CreateStaticMethod("defaultStatus", enumDecl, moduleDecl);
                staticMethod.AvailabilityAnnotations = floor;
                enumDecl.Methods.Add(staticMethod);
                break;
            default:
                var staticProperty = CreateStaticIntProperty("count", enumDecl, moduleDecl);
                staticProperty.AvailabilityAnnotations = floor;
                enumDecl.Properties.Add(staticProperty);
                break;
        }
        // An unfloored sibling of each member stays unguarded.
        enumDecl.Properties.Add(CreateStaticIntProperty("total", enumDecl, moduleDecl));

        var (csOutput, _) = EmitEnum(enumDecl, typeDatabase);

        var at = csOutput.IndexOf(signature, StringComparison.Ordinal);
        Assert.True(at >= 0, $"'{signature}' not emitted:\n{csOutput}");
        var attribute = csOutput.LastIndexOf("SupportedOSPlatform(\"ios99.0\")", at, StringComparison.Ordinal);
        Assert.True(attribute >= 0 && !csOutput[attribute..at].Contains('}'),
            $"'{signature}' carries no ios99.0 attribute:\n{csOutput}");
        var guard = csOutput.IndexOf("PlatformNotSupportedException", at, StringComparison.Ordinal);
        Assert.True(guard >= 0 && guard < csOutput.IndexOf("PInvoke_", at, StringComparison.Ordinal),
            $"'{signature}' reaches its P/Invoke before the floor guard:\n{csOutput}");
        var sibling = csOutput.IndexOf("int Total", StringComparison.Ordinal);
        Assert.True(sibling >= 0);
        Assert.DoesNotContain("PlatformNotSupportedException", csOutput[sibling..Math.Min(csOutput.Length, sibling + 200)]);
    }

    /// <summary>
    /// A floor on the simple enum alone (an enum the inventory's OS lacks) still reaches its extension
    /// members: the extensions class is a sibling of the enum and carries none of its attributes, so
    /// each member advertises the enum's floor and refuses a below-floor call itself.
    /// </summary>
    [Fact]
    public void Emit_SimpleEnumMember_OfAFlooredEnum_IsAttributedAndGuarded()
    {
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Status", moduleDecl, isFrozen: false);
        enumDecl.AvailabilityAnnotations = new List<AvailabilityAnnotation> { new("iOS", "99.0", null, null, false, false, null, null) };
        enumDecl.Cases.Add(CreateCase("active"));
        enumDecl.Cases.Add(CreateCase("inactive"));
        enumDecl.Properties.Add(CreateStaticIntProperty("count", enumDecl, moduleDecl));

        var (csOutput, _) = EmitEnum(enumDecl, typeDatabase);

        var at = csOutput.IndexOf("int Count", StringComparison.Ordinal);
        Assert.True(at >= 0, csOutput);
        var extensions = csOutput.IndexOf("StatusExtensions", StringComparison.Ordinal);
        var attribute = csOutput.LastIndexOf("SupportedOSPlatform(\"ios99.0\")", at, StringComparison.Ordinal);
        Assert.True(attribute > extensions, $"Count carries no ios99.0 attribute of its own:\n{csOutput}");
        var guard = csOutput.IndexOf("PlatformNotSupportedException", at, StringComparison.Ordinal);
        Assert.True(guard >= 0 && guard < csOutput.IndexOf("PInvoke_", at, StringComparison.Ordinal),
            $"Count reaches its P/Invoke before the floor guard:\n{csOutput}");
    }

    /// <summary>
    /// A no-payload case of a floored non-simple enum is built through Swift like any other member of
    /// the enum, so its accessor refuses a below-floor read even when the case declares no floor.
    /// </summary>
    [Fact]
    public void Emit_NoPayloadCase_OfAFlooredEnum_IsGuarded()
    {
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Shape", moduleDecl, isFrozen: false);
        enumDecl.AvailabilityAnnotations = new List<AvailabilityAnnotation> { new("iOS", "99.0", null, null, false, false, null, null) };
        var circle = CreateCase("circle");
        circle.AssociatedValues.Add(new NamedTypeSpec("Swift.Double"));
        enumDecl.Cases.Add(circle);
        enumDecl.Cases.Add(CreateCase("empty"));

        var (csOutput, _) = EmitEnum(enumDecl, typeDatabase);

        var empty = csOutput.IndexOf("public static Shape Empty", StringComparison.Ordinal);
        Assert.True(empty >= 0, csOutput);
        Assert.Contains("PlatformNotSupportedException", csOutput[empty..Math.Min(csOutput.Length, empty + 900)]);
    }

    /// <summary>
    /// A no-payload case of a non-simple enum floored above its enum is built through a Swift call
    /// (the case's tag, or the wrapper's case-by-index function), so its static accessor refuses a
    /// below-floor read before it; a case with no floor of its own is unguarded.
    /// </summary>
    [Fact]
    public void Emit_NoPayloadCase_FlooredAboveItsEnum_IsAttributedAndGuarded()
    {
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Shape", moduleDecl, isFrozen: false);
        var circle = CreateCase("circle");
        circle.AssociatedValues.Add(new NamedTypeSpec("Swift.Double"));
        enumDecl.Cases.Add(circle);
        enumDecl.Cases.Add(CreateCase("empty"));
        var added = CreateCase("unknownShape");
        added.AvailabilityAnnotations = new List<AvailabilityAnnotation> { new("iOS", "99.0", null, null, false, false, null, null) };
        enumDecl.Cases.Add(added);

        var (csOutput, _) = EmitEnum(enumDecl, typeDatabase);

        var at = csOutput.IndexOf("public static Shape UnknownShape", StringComparison.Ordinal);
        Assert.True(at >= 0, csOutput);
        var attribute = csOutput.LastIndexOf("SupportedOSPlatform(\"ios99.0\")", at, StringComparison.Ordinal);
        Assert.True(attribute >= 0 && !csOutput[attribute..at].Contains('}'), csOutput);
        Assert.Contains("PlatformNotSupportedException", csOutput[at..Math.Min(csOutput.Length, at + 900)]);
        var empty = csOutput.IndexOf("public static Shape Empty", StringComparison.Ordinal);
        Assert.True(empty >= 0, csOutput);
        Assert.DoesNotContain("PlatformNotSupportedException", csOutput[empty..Math.Min(csOutput.Length, empty + 300)]);
    }

    /// <summary>
    /// Equals, == and != of an Equatable enum-as-class all reach Swift's == through one wrapper,
    /// exported at the == operator's floor. An operator floored above its enum (a conformance the
    /// running OS lacks) is refused in the managed helper before the wrapper call.
    /// </summary>
    [Fact]
    public void Emit_EquatableEnum_WhoseEqualityIsFlooredAboveTheEnum_RefusesBeforeTheWrapper()
    {
        var typeDatabase = CreateTypeDatabase();
        typeDatabase.AsyncLibraryName = "TestModuleSwiftBindings";
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Shape", moduleDecl, isFrozen: false);
        var circle = CreateCase("circle");
        circle.AssociatedValues.Add(new NamedTypeSpec("Swift.Double"));
        enumDecl.Cases.Add(circle);
        enumDecl.Conformances.Add(new TypeConformance(
            SwiftTypeName.FromModuleQualifiedName("TestModule.Shape"),
            SwiftTypeName.FromModuleQualifiedName("Swift.Equatable"),
            "$s10TestModule5ShapeOSQAAMc"));
        ArgumentDecl Operand(string name) => new()
        {
            SwiftTypeSpec = new NamedTypeSpec("TestModule.Shape"), Name = name, PrivateName = name,
            IsInOut = false, IsGeneric = false, ParentDecl = null, ModuleDecl = moduleDecl,
        };
        enumDecl.Operators.Add(new OperatorDecl
        {
            Name = "==",
            OperatorSymbol = "==",
            Kind = OperatorKind.Binary,
            IsPrefix = false,
            UnderlyingMethod = new MethodDecl
            {
                Name = "==",
                MangledName = "$s10TestModule5ShapeO2eeoiySbAC_ACtFZ",
                MethodType = MethodType.Static,
                IsConstructor = false,
                CSSignature = new List<ArgumentDecl> { Operand(string.Empty), Operand("lhs"), Operand("rhs") },
                GenericParameters = new List<GenericArgumentDecl>(),
                ParentDecl = enumDecl,
                ModuleDecl = moduleDecl,
                Throws = false,
                IsAsync = false,
                IsSynthesizedAccessor = false,
            },
            ParentDecl = enumDecl,
            ModuleDecl = moduleDecl,
            AvailabilityAnnotations = new List<AvailabilityAnnotation> { new("iOS", "99.0", null, null, false, false, null, null) },
        });

        var (csOutput, swiftOutput) = EmitEnum(enumDecl, typeDatabase);

        Assert.Contains("@available(iOS 99.0, *)", swiftOutput);
        var helper = csOutput.IndexOf("private static bool _PInvoke_eq_pinned(", StringComparison.Ordinal);
        Assert.True(helper >= 0, csOutput);
        var call = csOutput.IndexOf("return PInvoke_eq(", helper, StringComparison.Ordinal);
        Assert.True(call > helper, csOutput);
        Assert.Contains("PlatformNotSupportedException", csOutput[helper..call]);
    }

    [Fact]
    public void CanSafelyEmitAsSimpleEnum_NoMembers_ReturnsTrue()
    {
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Direction", moduleDecl, isFrozen: false);
        enumDecl.Cases.Add(CreateCase("north"));
        enumDecl.Cases.Add(CreateCase("south"));

        Assert.True(EnumHandler.CanSafelyEmitAsSimpleEnum(enumDecl));
    }

    [Fact]
    public void CanSafelyEmitAsSimpleEnum_WithInstanceProperty_ReturnsTrue()
    {
        // BX2: Properties are emitted as extension getters or skipped — they don't block the gate
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Direction", moduleDecl, isFrozen: false);
        enumDecl.Cases.Add(CreateCase("north"));
        enumDecl.Properties.Add(CreateInstanceIntProperty("degrees", enumDecl, moduleDecl));

        Assert.True(EnumHandler.CanSafelyEmitAsSimpleEnum(enumDecl));
    }

    [Fact]
    public void CanSafelyEmitAsSimpleEnum_WithStaticProperty_ReturnsTrue()
    {
        // BX2: Static properties are emitted in extensions class or skipped — they don't block the gate
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Direction", moduleDecl, isFrozen: false);
        enumDecl.Cases.Add(CreateCase("north"));
        enumDecl.Properties.Add(CreateStaticIntProperty("count", enumDecl, moduleDecl));

        Assert.True(EnumHandler.CanSafelyEmitAsSimpleEnum(enumDecl));
    }

    [Fact]
    public void CanSafelyEmitAsSimpleEnum_WithStaticMethod_ReturnsTrue()
    {
        // BX2: Static methods are emitted in extensions class or skipped — they don't block the gate
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Direction", moduleDecl, isFrozen: false);
        enumDecl.Cases.Add(CreateCase("north"));
        enumDecl.Methods.Add(CreateStaticMethod("defaultDirection", enumDecl, moduleDecl));

        Assert.True(EnumHandler.CanSafelyEmitAsSimpleEnum(enumDecl));
    }

    [Fact]
    public void CanSafelyEmitAsSimpleEnum_WithComparisonOperator_ReturnsTrue()
    {
        // C# integral enums natively support <, >, <=, >= — Comparable conformance
        // should not force the enum to the class-based path.
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Direction", moduleDecl, isFrozen: false);
        enumDecl.Cases.Add(CreateCase("north"));
        enumDecl.Operators.Add(CreateOperator("<", enumDecl, moduleDecl));

        Assert.True(EnumHandler.CanSafelyEmitAsSimpleEnum(enumDecl));
    }

    [Fact]
    public void CanSafelyEmitAsSimpleEnum_WithCustomOperator_ReturnsFalse()
    {
        // Custom operators (e.g., +) force the class-based path.
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Direction", moduleDecl, isFrozen: false);
        enumDecl.Cases.Add(CreateCase("north"));
        enumDecl.Operators.Add(CreateOperator("+", enumDecl, moduleDecl));

        Assert.False(EnumHandler.CanSafelyEmitAsSimpleEnum(enumDecl));
    }

    [Fact]
    public void Emit_SimpleEnumWithExtensionMethod_EmitsExtensionClassAndSwiftWrapper()
    {
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Direction", moduleDecl, isFrozen: true);
        enumDecl.Cases.Add(CreateCase("north"));
        enumDecl.Cases.Add(CreateCase("south"));

        // Add an instance method returning the same enum type
        var oppositeMethod = new MethodDecl
        {
            Name = "opposite",
            MangledName = "$s10TestModule9DirectionO8oppositeA2CyF",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                new()
                {
                    SwiftTypeSpec = new NamedTypeSpec("TestModule.Direction"),
                    Name = string.Empty,
                    PrivateName = string.Empty,
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = null,
                    ModuleDecl = moduleDecl
                }
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = enumDecl,
            ModuleDecl = moduleDecl,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false
        };
        enumDecl.Methods.Add(oppositeMethod);

        var (csOutput, swiftOutput) = EmitEnum(enumDecl, typeDatabase);

        // C# should have enum + extensions class with Opposite method
        Assert.Contains("public enum Direction : int", csOutput);
        Assert.Contains("public static partial class DirectionExtensions", csOutput);
        Assert.Contains("public static Direction Opposite(this Direction self)", csOutput);
        Assert.Contains("(Direction)PInvoke_Opposite((int)self)", csOutput);
        // Simple enum P/Invoke uses its own emission path (LibraryImport, not PInvokeEmitter)
        Assert.Contains("LibraryImport(", csOutput);

        // Swift wrapper should have tag-to-case conversion
        Assert.Contains("guard let __sbSelf = __sbCaseOf_TestModule_Direction_", swiftOutput);
        Assert.Contains("case 0: return .north as ", swiftOutput);
        Assert.Contains("case 1: return .south as ", swiftOutput);
        Assert.Contains("__sbSelf.opposite()", swiftOutput);
    }

    [Fact]
    public void Emit_SimpleEnumWithSynthesizedHashMethod_EmitsAsSimpleEnum()
    {
        // Synthesized hash(into:) is filtered out by CanSafelyEmitAsSimpleEnum —
        // C# enums inherit GetHashCode() natively. The enum should NOT fall to class path.
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Color", moduleDecl, isFrozen: true);
        enumDecl.RawValueTypeName = "Int32";
        enumDecl.Cases.Add(CreateCase("red"));
        enumDecl.Cases.Add(CreateCase("blue"));
        // Conformance-aware: hash(into:) is only synthesized if enum conforms to Hashable
        enumDecl.Conformances.Add(new TypeConformance(
            enumDecl.SwiftTypeName,
            SwiftTypeName.FromModuleQualifiedName("Swift.Hashable"),
            ""));

        // Add the synthesized hash(into:) method — same shape as Swift compiler generates
        var hashMethod = new MethodDecl
        {
            Name = "hash",
            MangledName = "$s10TestModule5ColorO4hashySHzF",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                new()
                {
                    SwiftTypeSpec = new TupleTypeSpec(new List<TypeSpec>()),
                    Name = string.Empty,
                    PrivateName = string.Empty,
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = null,
                    ModuleDecl = moduleDecl
                },
                new()
                {
                    SwiftTypeSpec = new NamedTypeSpec("Swift.Hasher"),
                    Name = "into",
                    PrivateName = "hasher",
                    IsInOut = true,
                    IsGeneric = false,
                    ParentDecl = null,
                    ModuleDecl = moduleDecl
                }
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = enumDecl,
            ModuleDecl = moduleDecl,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false
        };
        enumDecl.Methods.Add(hashMethod);

        var (csOutput, _) = EmitEnum(enumDecl, typeDatabase);

        // Synthesized hash(into:) is excluded — emits as simple C# enum
        Assert.Contains("public enum Color", csOutput);
        Assert.DoesNotMatch(@"class Color\b", csOutput);
    }

    [Fact]
    public void Emit_SimpleEnumWithSynthesizedProperties_EmitsAsSimpleEnum()
    {
        // Synthesized Hashable/RawRepresentable properties (hashValue, rawValue) should
        // NOT block simple enum emission — C# enums handle these natively.
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Priority", moduleDecl, isFrozen: true);
        enumDecl.RawValueTypeName = "Int32";
        enumDecl.Cases.Add(CreateCase("low"));
        enumDecl.Cases.Add(CreateCase("high"));
        // Conformance-aware: properties only excluded if enum conforms to their source protocol
        enumDecl.Conformances.Add(new TypeConformance(
            enumDecl.SwiftTypeName,
            SwiftTypeName.FromModuleQualifiedName("Swift.Hashable"),
            ""));
        enumDecl.Conformances.Add(new TypeConformance(
            enumDecl.SwiftTypeName,
            SwiftTypeName.FromModuleQualifiedName("Swift.RawRepresentable"),
            ""));

        // Add synthesized properties: hashValue (Hashable) and rawValue (RawRepresentable)
        enumDecl.Properties.Add(new PropertyDecl
        {
            Name = "hashValue",
            SwiftTypeSpec = new NamedTypeSpec("Swift.Int"),
            HasStorage = false,
            IsStatic = false,
            Accessors = Array.Empty<AccessorDecl>(),
            ParentDecl = enumDecl,
            ModuleDecl = moduleDecl
        });
        enumDecl.Properties.Add(new PropertyDecl
        {
            Name = "rawValue",
            SwiftTypeSpec = new NamedTypeSpec("Swift.Int"),
            HasStorage = false,
            IsStatic = false,
            Accessors = Array.Empty<AccessorDecl>(),
            ParentDecl = enumDecl,
            ModuleDecl = moduleDecl
        });

        var (csOutput, _) = EmitEnum(enumDecl, typeDatabase);

        // Synthesized properties excluded — emits as C# enum, not class
        Assert.Contains("public enum Priority", csOutput);
        Assert.DoesNotMatch(@"class Priority\b", csOutput);
    }

    [Fact]
    public void Emit_SimpleEnumWithNonSynthesizedProperty_EmitsSimpleEnumSkipsProperty()
    {
        // BX2: A real (non-synthesized) property like "description" no longer forces class-based emission.
        // The property is skipped (no getter accessor) and the enum stays simple.
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Status", moduleDecl, isFrozen: true);
        enumDecl.RawValueTypeName = "Int32";
        enumDecl.Cases.Add(CreateCase("active"));
        enumDecl.Cases.Add(CreateCase("inactive"));

        // Add a real property with no accessor (will be skipped)
        enumDecl.Properties.Add(new PropertyDecl
        {
            Name = "description",
            SwiftTypeSpec = new NamedTypeSpec("Swift.String"),
            HasStorage = false,
            IsStatic = false,
            Accessors = Array.Empty<AccessorDecl>(),
            ParentDecl = enumDecl,
            ModuleDecl = moduleDecl
        });

        var (csOutput, _) = EmitEnum(enumDecl, typeDatabase);

        // BX2: enum still emits as simple (property skipped, not blocking)
        Assert.Contains("public enum Status", csOutput);
        Assert.DoesNotMatch(@"class Status\b", csOutput);
    }

    [Fact]
    public void Emit_RawValuePropertyWithoutConformance_EmitsSimpleEnumSkipsProperty()
    {
        // BX2: If an enum has a "rawValue" property but does NOT conform to RawRepresentable,
        // the property is user-defined, not synthesized — but it no longer blocks simple path.
        // The property is skipped (no getter accessor) and the enum stays simple.
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Flavor", moduleDecl, isFrozen: true);
        enumDecl.Cases.Add(CreateCase("sweet"));
        enumDecl.Cases.Add(CreateCase("sour"));
        // NO RawRepresentable conformance added — rawValue is user-defined
        enumDecl.Properties.Add(new PropertyDecl
        {
            Name = "rawValue",
            SwiftTypeSpec = new NamedTypeSpec("Swift.Int"),
            HasStorage = false,
            IsStatic = false,
            Accessors = Array.Empty<AccessorDecl>(),
            ParentDecl = enumDecl,
            ModuleDecl = moduleDecl
        });

        var (csOutput, _) = EmitEnum(enumDecl, typeDatabase);

        // BX2: enum still emits as simple (property skipped)
        Assert.Contains("public enum Flavor", csOutput);
        Assert.DoesNotContain("class Flavor", csOutput);
    }

    [Fact]
    public void Emit_ModuleInternalMethodDoesNotBlockSimpleEnum()
    {
        // Module-internal methods (@usableFromInline internal) appear in ABI JSON but
        // cannot be called from external Swift wrappers. They should not block simple
        // enum emission or be emitted as extension methods.
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Bit", moduleDecl, isFrozen: true);
        enumDecl.Cases.Add(CreateCase("zero"));
        enumDecl.Cases.Add(CreateCase("one"));

        // Add an internal method with unsupported param type — would block simple path
        // if not filtered by IsModuleInternal
        var internalMethod = new MethodDecl
        {
            Name = "inverted",
            MangledName = "$s10TestModule3BitO8invertedACyF",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            IsModuleInternal = true,
            CSSignature = new List<ArgumentDecl>
            {
                new()
                {
                    SwiftTypeSpec = new NamedTypeSpec("TestModule.Bit"),
                    Name = string.Empty,
                    PrivateName = string.Empty,
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = null,
                    ModuleDecl = moduleDecl
                }
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = enumDecl,
            ModuleDecl = moduleDecl,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false
        };
        enumDecl.Methods.Add(internalMethod);

        var (csOutput, _) = EmitEnum(enumDecl, typeDatabase);

        // Internal method excluded — emits as simple C# enum
        Assert.Contains("public enum Bit", csOutput);
        Assert.DoesNotContain("class Bit", csOutput);
        // Internal method should NOT appear as extension method
        Assert.DoesNotContain("Inverted", csOutput);
    }

    [Fact]
    public void Emit_ModuleInternalStaticMethodDoesNotBlockSimpleEnum()
    {
        // Module-internal static methods should not block simple enum emission,
        // just like module-internal instance methods.
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Flag", moduleDecl, isFrozen: true);
        enumDecl.Cases.Add(CreateCase("on"));
        enumDecl.Cases.Add(CreateCase("off"));

        var internalStaticMethod = new MethodDecl
        {
            Name = "makeDefault",
            MangledName = "$s10TestModule4FlagO11makeDefaultACyFZ",
            MethodType = MethodType.Static,
            IsConstructor = false,
            IsModuleInternal = true,
            CSSignature = new List<ArgumentDecl>
            {
                new()
                {
                    SwiftTypeSpec = new NamedTypeSpec("TestModule.Flag"),
                    Name = string.Empty,
                    PrivateName = string.Empty,
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = null,
                    ModuleDecl = moduleDecl
                }
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = enumDecl,
            ModuleDecl = moduleDecl,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false
        };
        enumDecl.Methods.Add(internalStaticMethod);

        var (csOutput, _) = EmitEnum(enumDecl, typeDatabase);

        // Internal static method excluded — emits as simple C# enum
        Assert.Contains("public enum Flag", csOutput);
        Assert.DoesNotContain("class Flag", csOutput);
        Assert.DoesNotContain("MakeDefault", csOutput);
    }

    [Fact]
    public void Emit_HashIntoWithoutHashableConformance_EmitsSimpleEnumSkipsMethod()
    {
        // BX2: If an enum has a hash(into:) method but does NOT conform to Hashable,
        // the method is user-defined, not synthesized — but it no longer blocks simple path.
        // The incompatible method (Hasher param) is skipped; enum stays simple.
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Token", moduleDecl, isFrozen: true);
        enumDecl.Cases.Add(CreateCase("a"));
        enumDecl.Cases.Add(CreateCase("b"));
        // NO Hashable conformance added

        var hashMethod = new MethodDecl
        {
            Name = "hash",
            MangledName = "$s10TestModule5TokenO4hashySHzF",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                new()
                {
                    SwiftTypeSpec = new TupleTypeSpec(new List<TypeSpec>()),
                    Name = string.Empty,
                    PrivateName = string.Empty,
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = null,
                    ModuleDecl = moduleDecl
                },
                new()
                {
                    SwiftTypeSpec = new NamedTypeSpec("Swift.Hasher"),
                    Name = "into",
                    PrivateName = "hasher",
                    IsInOut = true,
                    IsGeneric = false,
                    ParentDecl = null,
                    ModuleDecl = moduleDecl
                }
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = enumDecl,
            ModuleDecl = moduleDecl,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false
        };
        enumDecl.Methods.Add(hashMethod);

        var (csOutput, _) = EmitEnum(enumDecl, typeDatabase);

        // BX2: Incompatible method is skipped, enum still simple
        Assert.Contains("public enum Token", csOutput);
        Assert.DoesNotContain("class Token", csOutput);
        // hash(into:) should NOT be emitted (Hasher param unsupported)
        Assert.DoesNotContain("Hash", csOutput);
    }

    [Fact]
    public void Emit_EnumWithTupleAssociatedValue_EmitsTupleTryGet()
    {
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Payload", moduleDecl, isFrozen: true);
        var tupleCase = CreateCase("pair");
        tupleCase.AssociatedValues.Add(new TupleTypeSpec(new List<TypeSpec>
        {
            new NamedTypeSpec("Swift.Int"),
            new NamedTypeSpec("Swift.Bool")
        }));
        enumDecl.Cases.Add(tupleCase);
        enumDecl.Cases.Add(CreateCase("none"));

        var (csOutput, _) = EmitEnum(enumDecl, typeDatabase);

        Assert.Contains("public bool TryGetPair([MaybeNullWhen(false)] out nint value0, [MaybeNullWhen(false)] out bool value1)", csOutput);
        Assert.Contains("Pair = 0,", csOutput);
        Assert.Contains("None = 1,", csOutput);
    }

    /// <summary>
    /// An indirect case stores a reference to a heap box where its payload would be. TryGet reads the
    /// payload out of the box (projecting it, copying it at +1, releasing the box reference the enum
    /// copy held) and marshals from that copy, never from the enum's own bytes. Covers a case declared
    /// indirect and every payload case of an enum declared indirect, frozen or not.
    /// </summary>
    [Theory]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    public void Emit_IndirectCaseTryGet_ReadsThePayloadOutOfItsBox(bool caseIndirect, bool enumIndirect, bool isFrozen)
    {
        var typeDatabase = CreateTypeDatabaseWithString();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Node", moduleDecl, isFrozen);
        enumDecl.IsIndirect = enumIndirect;
        var number = CreateCase("number");
        number.AssociatedValues.Add(new NamedTypeSpec("Swift.Int"));
        number.IsIndirect = caseIndirect;
        enumDecl.Cases.Add(number);
        var text = CreateCase("text");
        text.AssociatedValues.Add(new NamedTypeSpec("Swift.String"));
        text.IsIndirect = caseIndirect;
        enumDecl.Cases.Add(text);
        var pair = CreateCase("pair");
        pair.AssociatedValues.Add(new TupleTypeSpec(new List<TypeSpec> { new NamedTypeSpec("Swift.Int"), new NamedTypeSpec("Swift.Bool") }));
        pair.IsIndirect = caseIndirect;
        enumDecl.Cases.Add(pair);
        enumDecl.Cases.Add(CreateCase("none"));

        var (csOutput, _) = EmitEnum(enumDecl, typeDatabase);

        // The record is found by the case's tag in the running library (payload cases first, in
        // declaration order), which a module built without reflection names still has.
        string TagOf(EnumCaseDecl c) => enumDecl.HasNameKeyedCaseIds
            ? $"_swiftCaseTagMap.ToTag({enumDecl.GetCaseId(c)}u)"
            : $"{enumDecl.GetCaseTag(c)}u";
        if (isFrozen)
            Assert.Equal(new[] { "0u", "1u", "2u" }, new[] { TagOf(number), TagOf(text), TagOf(pair) });

        var numberBody = TryGetBody(csOutput, "TryGetNumber");
        AssertTakesFromBoxBeforeReading(numberBody, TagOf(number), "number");
        Assert.DoesNotMatch(@"\(\w+\*\)enumCopy|ReadUnaligned<\w+>\(enumCopy", numberBody);

        var textBody = TryGetBody(csOutput, "TryGetText");
        AssertTakesFromBoxBeforeReading(textBody, TagOf(text), "text");
        Assert.DoesNotContain("enumCopy)", textBody[textBody.IndexOf("TakeFromBox(", StringComparison.Ordinal)..].Replace("TakeFromBox(enumCopy", ""));

        // A boxed tuple is copied with, and read at the offsets of, the tuple metadata the enum names.
        var pairBody = TryGetBody(csOutput, "TryGetPair");
        var lookup = pairBody.IndexOf($"IndirectEnumPayload.GetPayloadMetadata(metadata, {TagOf(pair)}, \"pair\")", StringComparison.Ordinal);
        var take = pairBody.IndexOf("IndirectEnumPayload.TakeFromBox(", StringComparison.Ordinal);
        Assert.True(lookup >= 0 && take > lookup, pairBody);
        Assert.True(lookup < pairBody.IndexOf("InitializeWithCopy(", StringComparison.Ordinal), pairBody);
        Assert.Matches(@"var tupleMetadata\w* = \(TupleTypeMetadata\*\)payloadMetadata\w*\.Handle;", pairBody);
        Assert.DoesNotContain("GetTupleMetadata_Pair()", pairBody);
        Assert.Matches(@"payloadCopy\w* \+ \(int\)offset0", pairBody);
        Assert.DoesNotMatch(@"enumCopy\w* \+ \(int\)offset", pairBody);
    }

    /// <summary>A case that is not indirect keeps reading its payload in place from the projected copy.</summary>
    [Fact]
    public void Emit_InlineCaseTryGet_ReadsThePayloadInPlace()
    {
        var typeDatabase = CreateTypeDatabaseWithString();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Node", moduleDecl, isFrozen: false);
        var number = CreateCase("number");
        number.AssociatedValues.Add(new NamedTypeSpec("Swift.Int"));
        enumDecl.Cases.Add(number);
        var boxed = CreateCase("boxed");
        boxed.AssociatedValues.Add(new NamedTypeSpec("Swift.Int"));
        boxed.IsIndirect = true;
        enumDecl.Cases.Add(boxed);
        enumDecl.Cases.Add(CreateCase("none"));

        var (csOutput, _) = EmitEnum(enumDecl, typeDatabase);

        var numberBody = TryGetBody(csOutput, "TryGetNumber");
        Assert.DoesNotContain("TakeFromBox", numberBody);
        Assert.DoesNotContain("payloadCopy", numberBody);
        Assert.Contains("TakeFromBox", TryGetBody(csOutput, "TryGetBoxed"));
    }

    // The payload's metadata is looked up from the enum's own records (by case tag) before the enum
    // is copied; the box is taken after the projection into a buffer the marshal then reads; the enum
    // copy is not read after that.
    private static void AssertTakesFromBoxBeforeReading(string body, string tag, string caseName)
    {
        var lookup = body.IndexOf($"var payloadMetadata = global::Swift.Runtime.IndirectEnumPayload.GetPayloadMetadata(metadata, {tag}, \"{caseName}\");", StringComparison.Ordinal);
        var copy = body.IndexOf("InitializeWithCopy(enumCopy", StringComparison.Ordinal);
        var project = body.IndexOf("DestructiveProjectEnumData(enumCopy", StringComparison.Ordinal);
        var take = body.IndexOf("global::Swift.Runtime.IndirectEnumPayload.TakeFromBox(enumCopy, payloadCopy, payloadMetadata);", StringComparison.Ordinal);
        Assert.True(lookup >= 0 && copy > lookup, body);
        Assert.True(project >= 0 && take > project, body);
        Assert.Contains("byte* payloadCopy = stackalloc byte[(int)payloadMetadata.Size];", body);
        Assert.Contains("payloadCopy", body[(take + 10)..].Replace("TakeFromBox(enumCopy, payloadCopy", ""));
        Assert.DoesNotContain("enumCopy", body[(take + 1)..].Replace("TakeFromBox(enumCopy", ""));
    }

    // SwiftString copies the buffer it is built from into one of its own, so a TryGet that allocates
    // the temporary itself and hands it to MarshalFromSwift leaks that buffer on every call. A tuple
    // element takes the wrapper-backed arm, so the extraction must go through the runtime's
    // borrowed-source copy, which frees the temporary according to how the wrapper constructs
    // itself. (A bare String payload takes the string projection arm, which reads the enum copy in
    // place and never allocates.)
    [Fact]
    public void Emit_EnumWithStringTupleElement_ExtractsThroughRuntimeCopyWithoutGeneratedAlloc()
    {
        var typeDatabase = CreateTypeDatabaseWithManagedString();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Payload", moduleDecl, isFrozen: true);
        var stringCase = CreateCase("named");
        stringCase.AssociatedValues.Add(new TupleTypeSpec(new List<TypeSpec>
        {
            new NamedTypeSpec("Swift.String"),
            new NamedTypeSpec("Swift.Int")
        }));
        enumDecl.Cases.Add(stringCase);
        enumDecl.Cases.Add(CreateCase("none"));

        var (csOutput, _) = EmitEnum(enumDecl, typeDatabase);

        var bodyStart = csOutput.IndexOf("public bool TryGetNamed(", StringComparison.Ordinal);
        Assert.True(bodyStart >= 0, "TryGetNamed is emitted");
        var bodyEnd = csOutput.IndexOf("return true;", bodyStart, StringComparison.Ordinal);
        var tryGetBody = csOutput.Substring(bodyStart, bodyEnd - bodyStart);

        Assert.Contains("SwiftMarshal.MarshalExtractedPayloadValue<Swift.SwiftString>(enumCopy + (int)offset0", tryGetBody);
        Assert.DoesNotContain("NativeMemory.Alloc(", tryGetBody);
        // The enum copy's own +1 on the element is still released at the element's offset.
        Assert.Contains("Destroy(enumCopy + (int)offset0, _value0_meta)", tryGetBody);
    }

    [Fact]
    public void Emit_GenericEnumTypeParameterPayload_ExtractsReferenceAndValuePayloadsViaTheirOwnRoutes()
    {
        // The payload type is only known at run time, so the ISwiftObject arm must route through the
        // same runtime copy as the concrete arm; only plain values keep a generated heap copy, which
        // they destroy and free themselves.
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Holder", moduleDecl, isFrozen: true);
        enumDecl.GenericParameters.Add(new GenericArgumentDecl(
            "τ_0_0",
            "T",
            new List<GenericParameterConformance>(),
            new List<GenericParameterConformance>()));
        var wrappedCase = CreateCase("wrapped");
        wrappedCase.AssociatedValues.Add(new NamedTypeSpec("τ_0_0"));
        enumDecl.Cases.Add(wrappedCase);
        enumDecl.Cases.Add(CreateCase("empty"));

        var (csOutput, _) = EmitEnum(enumDecl, typeDatabase);

        Assert.Contains("TryGetWrapped(", csOutput);
        Assert.Contains("SwiftMarshal.MarshalExtractedPayloadValue<T>(", csOutput);
        var alloc = csOutput.IndexOf("NativeMemory.Alloc(", StringComparison.Ordinal);
        Assert.True(alloc >= 0, "plain-value arm keeps its own heap copy");
        Assert.True(csOutput.IndexOf("NativeMemory.Free(", alloc, StringComparison.Ordinal) > alloc,
            "the generated heap copy is freed in the arm that allocates it");

        Assert.Contains("public bool TryGetWrapped", csOutput);
        Assert.Contains("metadata.ValueWitnessTable->DestructiveProjectEnumData(enumCopy, metadata);", csOutput);
        // Hoisted runtime metadata used by both branches.
        Assert.Contains("var __value_meta = global::Swift.Runtime.TypeMetadata.GetTypeMetadataOrThrow<T>();", csOutput);
        // Class-T branch: metadata kind dispatch + pointer dereference, then adopt the
        // enum-copy's existing +1 directly via MarshalFromSwift (no explicit retain).
        Assert.Contains("__value_meta.Kind == global::Swift.Runtime.TypeMetadataKind.Class", csOutput);
        Assert.Contains("var __value_classPtr = *(IntPtr*)(enumCopy);", csOutput);
        // No explicit retain: MarshalFromSwift ADOPTS the +1 the enum-level InitializeWithCopy
        // already deposited on the never-destroyed enumCopy. An extra retain (either family)
        // over-retains by +1 per extraction and the payload never deallocs (issue #40).
        Assert.DoesNotContain("global::Swift.Runtime.Arc.UnknownObjectRetain(__value_classPtr);", csOutput);
        Assert.DoesNotContain("global::Swift.Runtime.Arc.Retain(__value_classPtr);", csOutput);
        Assert.Contains("SwiftMarshal.MarshalFromSwift<T>(__value_classPtr)", csOutput);
        // Non-class wrapper-backed T: the runtime copies the element out of the source and owns
        // its temporary buffer. Must NOT pass the stack buffer pointer directly.
        Assert.Contains("if (typeof(global::Swift.Runtime.ISwiftObject).IsAssignableFrom(typeof(T)))", csOutput);
        Assert.Contains("SwiftMarshal.MarshalExtractedPayloadValue<T>((void*)(enumCopy), __value_meta.Size)", csOutput);
        // Non-class plain T: heap-alloc + InitializeWithCopy, read by value, then Destroy + Free.
        Assert.Contains("void* __value_heap = global::System.Runtime.InteropServices.NativeMemory.Alloc(__value_meta.Size);", csOutput);
        Assert.Contains("__value_meta.ValueWitnessTable->InitializeWithCopy(__value_heap, (void*)(enumCopy), __value_meta);", csOutput);
        Assert.Contains("SwiftMarshal.MarshalFromSwift<T>(new IntPtr(__value_heap))", csOutput);
        Assert.Contains("__value_meta.ValueWitnessTable->Destroy(__value_heap, __value_meta);", csOutput);
        Assert.Contains("global::System.Runtime.InteropServices.NativeMemory.Free(__value_heap);", csOutput);
        // Both non-class arms copied, so the enum copy's own +1 on the payload is released.
        Assert.Contains("__value_meta.ValueWitnessTable->Destroy((void*)(enumCopy), __value_meta);", csOutput);
        // The pre-fix shape — passing the stack buffer pointer to MarshalFromSwift —
        // must not regress.
        Assert.DoesNotContain("SwiftMarshal.MarshalFromSwift<T>(new IntPtr(enumCopy))", csOutput);
        Assert.DoesNotContain("SwiftMarshal.MarshalFromSwift<T>(*(IntPtr*)(enumCopy))", csOutput);
    }

    // A TryGet copies the enum (+1 on every reference in the payload) and never destroys the copy,
    // so each payload read has to consume that +1 exactly once. The runtime collection and Optional
    // carriers copy on construction, so the read must also release the slot it read from.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Emit_BoundGenericPayload_ConsumesTheEnumCopysReference(bool asTupleElement)
    {
        var typeDatabase = CreateTypeDatabaseWithArray();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Payload", moduleDecl, isFrozen: true);
        var listCase = CreateCase("list");
        var arrayOfInt = new NamedTypeSpec("Swift.Array", new NamedTypeSpec("Swift.Int"));
        listCase.AssociatedValues.Add(asTupleElement
            ? new TupleTypeSpec(new List<TypeSpec> { arrayOfInt, new NamedTypeSpec("Swift.Int") })
            : arrayOfInt);
        enumDecl.Cases.Add(listCase);
        enumDecl.Cases.Add(CreateCase("none"));

        var (csOutput, _) = EmitEnum(enumDecl, typeDatabase);

        var body = TryGetBody(csOutput, "TryGetList");
        Assert.Matches(@"MarshalFromSwiftObjectConsuming<[\w.:]*SwiftArray<", body);
        Assert.DoesNotMatch(@"MarshalFromSwift<[\w.:]*SwiftArray<", body);
    }

    // A case-identity enum's in-memory tag is not its C# constant (a hidden case can sit before
    // the published ones), so a payload of one is read through its case codec, as a move: the
    // enum copy is never destroyed, and a hidden payload case holds a reference. In a tuple payload
    // its offset comes from its own metadata, not from an integer's.
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public void Emit_SimpleEnumPayload_ReadsACaseIdentityEnumThroughItsCodec(bool asTupleElement, bool caseIdentity)
    {
        var typeDatabase = CreateTypeDatabaseWithArray();
        var testModule = new ModuleTypeDatabase("Shapes", "/tmp/Shapes.dylib");
        testModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("Shapes.Shift"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("Shapes", "Shift"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Shapes.Shift"),
                MetadataAccessor = "$s6Shapes5ShiftOMa",
                Flags = TypeRecordFlags.SimpleEnum,
                Kind = TypeRecordKind.Enum,
                RawValueTypeName = caseIdentity ? null : "Int",
                CrossingCases = caseIdentity ? new[] { new SimpleEnumCrossingCase("first", 0, null), new SimpleEnumCrossingCase("second", 1, null) } : null,
                CrossingSlotCount = 2,
            });
        typeDatabase.AddModuleDatabase(testModule);
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Holder", moduleDecl, isFrozen: true);
        var shiftCase = CreateCase("shift");
        var shift = new NamedTypeSpec("Shapes.Shift");
        shiftCase.AssociatedValues.Add(asTupleElement
            ? new TupleTypeSpec(new List<TypeSpec> { new NamedTypeSpec("Swift.Int"), shift })
            : shift);
        enumDecl.Cases.Add(shiftCase);
        enumDecl.Cases.Add(CreateCase("none"));

        var (csOutput, _) = EmitEnum(enumDecl, typeDatabase);

        var body = TryGetBody(csOutput, "TryGetShift");
        if (caseIdentity)
        {
            Assert.Matches(@"MarshalMovedValueFromSlot<[\w.:]*Shift>\(\(void\*\)\(enumCopy", body);
            Assert.DoesNotMatch(@"\([\w.:]*Shift\)\(\*", body);
            // Swift stores the enum as its own tag, so the tuple's offsets come from its metadata.
            if (asTupleElement)
                Assert.Matches(@"elementMetadataArray\[1\] = [\w.:]*TypeMetadata\.GetTypeMetadataOrThrow<[\w.:]*Shift>\(\)", csOutput);
        }
        else
        {
            Assert.DoesNotContain("MarshalMovedValueFromSlot", body);
        }
    }

    [Fact]
    public void Emit_ObjCClassPayload_AdoptsTheEnumCopysReference()
    {
        var typeDatabase = CreateTypeDatabaseWithObjCClass();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Payload", moduleDecl, isFrozen: true);
        var objectCase = CreateCase("object");
        objectCase.AssociatedValues.Add(new NamedTypeSpec("Foundation.NSObject"));
        enumDecl.Cases.Add(objectCase);
        enumDecl.Cases.Add(CreateCase("none"));

        var (csOutput, _) = EmitEnum(enumDecl, typeDatabase);

        var body = TryGetBody(csOutput, "TryGetObject");
        Assert.Matches(@"GetINativeObject<[\w.:]*NSObject>\(\*\(IntPtr\*\)\(enumCopy\), true\)", body);
        Assert.DoesNotContain("GetNSObject", body);
        Assert.DoesNotContain("MarshalFromSwift<", body);
    }

    // An optional Objective-C object is one nullable pointer holding the enum copy's +1. Carried
    // through SwiftOptional<IntPtr> (a trivial optional, whose destroy releases nothing) and read
    // with the non-owning GetNSObject, that +1 leaked on every read; the wrapper adopts it instead.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Emit_OptionalObjCClassPayload_AdoptsTheEnumCopysReference(bool asTupleElement)
    {
        var typeDatabase = CreateTypeDatabaseWithObjCClass(withOptional: true);
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Payload", moduleDecl, isFrozen: true);
        var objectCase = CreateCase("maybe");
        var optionalObject = new NamedTypeSpec("Swift.Optional", new NamedTypeSpec("Foundation.NSObject"));
        objectCase.AssociatedValues.Add(asTupleElement
            ? new TupleTypeSpec(new List<TypeSpec> { new NamedTypeSpec("Swift.Int"), optionalObject })
            : optionalObject);
        enumDecl.Cases.Add(objectCase);
        enumDecl.Cases.Add(CreateCase("none"));

        var (csOutput, _) = EmitEnum(enumDecl, typeDatabase);

        var body = TryGetBody(csOutput, "TryGetMaybe");
        Assert.Matches(@"GetINativeObject<[\w.:]*NSObject>\(_\w+_raw, true\)", body);
        Assert.Contains("== IntPtr.Zero ?", body);
        Assert.Contains(asTupleElement ? "enumCopy + (int)offset1" : "*(IntPtr*)(enumCopy)", body);
        Assert.DoesNotContain("GetNSObject", body);
        Assert.DoesNotContain("SwiftOptional", body);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Emit_DataPayload_ReleasesTheStorageAfterCopyingTheBytesOut(bool asTupleElement)
    {
        var typeDatabase = CreateTypeDatabaseWithData();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Payload", moduleDecl, isFrozen: true);
        var bytesCase = CreateCase("bytes");
        var data = new NamedTypeSpec("Foundation.Data");
        bytesCase.AssociatedValues.Add(asTupleElement
            ? new TupleTypeSpec(new List<TypeSpec> { new NamedTypeSpec("Swift.Int"), data })
            : data);
        enumDecl.Cases.Add(bytesCase);
        enumDecl.Cases.Add(CreateCase("none"));

        var (csOutput, _) = EmitEnum(enumDecl, typeDatabase);

        var body = TryGetBody(csOutput, "TryGetBytes");
        var toBytes = body.IndexOf(".ToByteArray()", StringComparison.Ordinal);
        Assert.True(toBytes >= 0, "the bytes are copied out");
        var destroy = body.IndexOf("ValueWitnessTable->Destroy(", toBytes, StringComparison.Ordinal);
        Assert.True(destroy > toBytes, "the Data payload is destroyed after its bytes are copied out");
        Assert.Contains(asTupleElement ? "enumCopy + (int)offset1" : "(void*)(enumCopy)", body.Substring(destroy));
    }

    // A URL (or another Objective-C-bridgeable Swift value) is stored in the payload as the Swift
    // struct, whose first word is not an NSURL, and a collection of them is native Swift storage
    // whose elements are unbridged. Only Swift's bridge can read either, so without a wrapper
    // library to carry that bridge the accessor is refused and reported; the factory stays.
    [Theory]
    [InlineData("direct")]
    [InlineData("optional")]
    [InlineData("tuple")]
    [InlineData("array")]
    [InlineData("optional-array")]
    [InlineData("dictionary")]
    [InlineData("set")]
    public void Emit_ObjCBridgeablePayload_WithoutWrapperLibrary_RefusesTryGetAndReportsIt(string shape)
    {
        var (csOutput, _, report) = EmitBridgedPayloadEnum(CreateTypeDatabaseWithObjCBridgeableUrl(), BridgedShape(shape));

        Assert.DoesNotContain("TryGetLink", csOutput);
        Assert.Contains("TryGetCode", csOutput);
        Assert.NotNull(report);
        Assert.Contains(report!.SkippedItems, i => i.Name == "TryGetLink" && i.Reason == SkipReason.UnsupportedType);
    }

    // With a wrapper library, TryGet reads the payload through a Swift bridge that matches the
    // case on the live enum value and returns it bridged at +1. The C# side adopts that +1 once
    // and never takes an enum copy, so nothing in the copy needs releasing.
    [Theory]
    [InlineData("direct", false)]
    [InlineData("optional", true)]
    [InlineData("array", false)]
    [InlineData("optional-array", true)]
    [InlineData("dictionary", false)]
    [InlineData("set", false)]
    public void Emit_ObjCBridgeablePayload_ReadsThroughTheSwiftBridgeAndAdoptsItsReference(string shape, bool optional)
    {
        var typeDatabase = CreateTypeDatabaseWithObjCBridgeableUrl();
        typeDatabase.AsyncLibraryName = "TestModuleSwiftBindings";

        var (csOutput, swiftOutput, report) = EmitBridgedPayloadEnum(typeDatabase, BridgedShape(shape));

        var body = TryGetBody(csOutput, "TryGetLink");
        Assert.Contains("_payload.DangerousGetHandle()", body);
        Assert.DoesNotContain("enumCopy", body);
        Assert.DoesNotContain("InitializeWithCopy", body);
        switch (shape)
        {
            case "direct" or "optional":
                Assert.Matches(@"GetINativeObject<[\w.:]*NSUrl>\(_value_raw, true\)", body);
                break;
            case "array" or "optional-array":
                Assert.Matches(@"ArrayFromHandleFunc<[\w.:]*NSUrl>\(_value_raw, .*, true\)", body);
                break;
            case "dictionary":
                Assert.Matches(@"GetINativeObject<[\w.:]*NSDictionary>\(_value_raw, true\)", body);
                break;
            case "set":
                Assert.Matches(@"GetINativeObject<[\w.:]*NSSet>\(_value_raw, true\)", body);
                break;
        }
        Assert.Equal(optional, body.Contains("_value_raw == global::System.IntPtr.Zero ?", StringComparison.Ordinal)
            || body.Contains("_value_raw == IntPtr.Zero ?", StringComparison.Ordinal));

        Assert.Contains(optional ? "guard case let .link(value?) = enumPtr.assumingMemoryBound(to: TestModule.Payload.self).pointee"
                                 : "guard case let .link(value) = enumPtr.assumingMemoryBound(to: TestModule.Payload.self).pointee", swiftOutput);
        Assert.Contains("Swift.Unmanaged.passRetained(value as Swift.AnyObject).toOpaque()", swiftOutput);
        var symbol = Regex.Match(swiftOutput, @"@_cdecl\(""(SBW_TestModule_Payload_link_payload_\w+)""\)");
        Assert.True(symbol.Success, "the payload bridge is a @_cdecl wrapper");
        Assert.Contains($"EntryPoint = \"{symbol.Groups[1].Value}\"", csOutput);
        Assert.DoesNotContain(report!.SkippedItems, i => i.Name == "TryGetLink");
    }

    // A tuple payload holding a bridged value has no single-value bridge, and the raw tuple read
    // would misread the Swift values; with or without a wrapper library the accessor is refused.
    [Theory]
    [InlineData("tuple")]
    [InlineData("tuple-array")]
    public void Emit_ObjCBridgeableTupleElement_RefusesTryGetEvenWithWrapperLibrary(string shape)
    {
        var typeDatabase = CreateTypeDatabaseWithObjCBridgeableUrl();
        typeDatabase.AsyncLibraryName = "TestModuleSwiftBindings";

        var (csOutput, swiftOutput, report) = EmitBridgedPayloadEnum(typeDatabase, BridgedShape(shape));

        Assert.DoesNotContain("TryGetLink", csOutput);
        Assert.DoesNotContain("_payload_", swiftOutput);
        Assert.Contains(report!.SkippedItems, i => i.Name == "TryGetLink" && i.Reason == SkipReason.UnsupportedType);
    }

    // `case link(URL)` beside `case link(primary: URL)` of a frozen enum: Swift builds each by its full
    // name, but every `case .link…` pattern is ambiguous, so a payload bridge for either would not
    // compile. Both readers are refused, while both factories and the tag still bind.
    [Fact]
    public void Emit_ObjCBridgeablePayload_OnCasesSharingABaseName_RefusesTheReaders()
    {
        var typeDatabase = CreateTypeDatabaseWithObjCBridgeableUrl();
        typeDatabase.AsyncLibraryName = "TestModuleSwiftBindings";
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Payload", moduleDecl, isFrozen: true);
        foreach (var label in new[] { "", "primary" })
        {
            var linkCase = CreateCase("link");
            linkCase.AssociatedValues.Add(new NamedTypeSpec("Foundation.URL") { TypeLabel = label });
            enumDecl.Cases.Add(linkCase);
        }

        var (csOutput, swiftOutput, report) = EmitReported(enumDecl, typeDatabase);

        Assert.DoesNotContain("guard case let .link", swiftOutput);
        Assert.DoesNotContain("_payload_", swiftOutput);
        foreach (var reader in new[] { "TryGetLink", "TryGetLinkPrimary" })
        {
            Assert.DoesNotContain($"bool {reader}(", csOutput);
            Assert.Contains(report!.SkippedItems, i => i.Name == reader && i.Reason == SkipReason.UnsupportedType
                && i.Details!.Contains("shares its base name", StringComparison.Ordinal));
        }
        Assert.Contains("Payload Link(", csOutput);
        Assert.Contains("Payload LinkPrimary(", csOutput);
        Assert.Contains(".link(primary: ", swiftOutput);
    }

    // The payload bridge returns one value or one collection, wrapped at most once in Optional.
    // A bridgeable value any deeper (a nested Optional, an optional tuple) must not fall through
    // to a read of the enum's storage, which hands its unbridged Swift word to Objective-C.
    [Theory]
    [InlineData("double-optional")]
    [InlineData("double-optional-array")]
    [InlineData("optional-tuple")]
    public void Emit_ObjCBridgeableValueInUnbridgedShape_RefusesTryGetEvenWithWrapperLibrary(string shape)
    {
        var typeDatabase = CreateTypeDatabaseWithObjCBridgeableUrl();
        typeDatabase.AsyncLibraryName = "TestModuleSwiftBindings";

        var (csOutput, swiftOutput, report) = EmitBridgedPayloadEnum(typeDatabase, BridgedShape(shape));

        Assert.DoesNotContain("TryGetLink", csOutput);
        Assert.Contains("TryGetCode", csOutput);
        Assert.DoesNotContain("_payload_", swiftOutput);
        Assert.Contains(report!.SkippedItems, i => i.Name == "TryGetLink" && i.Reason == SkipReason.UnsupportedType);
    }

    // An existential of a protocol the database has no record for marshals as a bare
    // ExistentialContainerN, which owns nothing: the TryGet copy's +1 on the boxed value would
    // leak on every read, so the accessor is refused and reported.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Emit_UnrecordedExistentialPayload_RefusesTryGetAndReportsIt(bool asTupleElement)
    {
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Payload", moduleDecl, isFrozen: true);
        var describedCase = CreateCase("described");
        var existential = new ProtocolListTypeSpec(new[] { new NamedTypeSpec("Swift.CustomStringConvertible") });
        describedCase.AssociatedValues.Add(asTupleElement
            ? new TupleTypeSpec(new List<TypeSpec> { existential, new NamedTypeSpec("Swift.Int") })
            : existential);
        enumDecl.Cases.Add(describedCase);
        var codeCase = CreateCase("code");
        codeCase.AssociatedValues.Add(new NamedTypeSpec("Swift.Int"));
        enumDecl.Cases.Add(codeCase);

        var (csOutput, _, report) = EmitReported(enumDecl, typeDatabase);

        Assert.DoesNotContain("TryGetDescribed", csOutput);
        Assert.Contains("TryGetCode", csOutput);
        Assert.Contains(report!.SkippedItems, i => i.Name == "TryGetDescribed" && i.Reason == SkipReason.UnsupportedType);
    }

    /// <summary>
    /// A payload that is a collection Swift bridges to Objective-C (a URL key) holding a Swift struct
    /// is refused for the case factory and TryGet alike, with the reason, rather than emitted with a
    /// cast from the struct to an Objective-C object that does not compile.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Emit_CaseCarryingABridgedDictionaryOfStructs_RefusesFactoryAndTryGet(bool besideAnotherValue)
    {
        var typeDatabase = CreateTypeDatabaseWithObjCBridgeableUrl();
        typeDatabase.AddOutOfModuleTypes(new[]
        {
            (identifier: SwiftTypeName.FromModuleQualifiedName("TestModule.Point"), record: new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", "Point"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.Point"),
                MetadataAccessor = "$s10TestModule5PointVMa",
                Flags = TypeRecordFlags.Frozen,
                Kind = TypeRecordKind.Struct,
                InlineSize = 16,
            })
        });
        var dictionary = new NamedTypeSpec("Swift.Dictionary", new NamedTypeSpec("Foundation.URL"), new NamedTypeSpec("TestModule.Point"));
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Payload", moduleDecl, isFrozen: true);
        var linkCase = CreateCase("link");
        linkCase.AssociatedValues.Add(dictionary);
        if (besideAnotherValue)
            linkCase.AssociatedValues.Add(new NamedTypeSpec("Swift.Int"));
        enumDecl.Cases.Add(linkCase);
        var codeCase = CreateCase("code");
        codeCase.AssociatedValues.Add(new NamedTypeSpec("Swift.Int"));
        enumDecl.Cases.Add(codeCase);

        var (csOutput, _, report) = EmitReported(enumDecl, typeDatabase);

        Assert.DoesNotContain(" Link(", csOutput);
        Assert.DoesNotContain("TryGetLink", csOutput);
        Assert.Contains("TryGetCode", csOutput);
        Assert.Contains(report!.SkippedItems, i => i.Name == "Link" && i.Reason == SkipReason.UnsupportedSignature);
        Assert.Contains(report.SkippedItems, i => i.Name == "TryGetLink" && i.Reason == SkipReason.UnsupportedSignature);
    }

    private static TypeSpec BridgedShape(string shape)
    {
        var url = new NamedTypeSpec("Foundation.URL");
        var urls = new NamedTypeSpec("Swift.Array", url);
        return shape switch
        {
            "optional" => new NamedTypeSpec("Swift.Optional", url),
            "double-optional" => new NamedTypeSpec("Swift.Optional", new NamedTypeSpec("Swift.Optional", url)),
            "double-optional-array" => new NamedTypeSpec("Swift.Optional", new NamedTypeSpec("Swift.Optional", urls)),
            "optional-tuple" => new NamedTypeSpec("Swift.Optional", new TupleTypeSpec(new List<TypeSpec> { url, new NamedTypeSpec("Swift.Int") })),
            "tuple" => new TupleTypeSpec(new List<TypeSpec> { url, new NamedTypeSpec("Swift.Int") }),
            "tuple-array" => new TupleTypeSpec(new List<TypeSpec> { urls, new NamedTypeSpec("Swift.Int") }),
            "array" => urls,
            "optional-array" => new NamedTypeSpec("Swift.Optional", urls),
            "dictionary" => new NamedTypeSpec("Swift.Dictionary", new NamedTypeSpec("Swift.String"), url),
            "set" => new NamedTypeSpec("Swift.Set", url),
            _ => url,
        };
    }

    private static (string csOutput, string swiftOutput, BindingReport? report) EmitBridgedPayloadEnum(TypeDatabase typeDatabase, TypeSpec payload)
    {
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Payload", moduleDecl, isFrozen: true);
        var linkCase = CreateCase("link");
        linkCase.AssociatedValues.Add(payload);
        enumDecl.Cases.Add(linkCase);
        var codeCase = CreateCase("code");
        codeCase.AssociatedValues.Add(new NamedTypeSpec("Swift.Int"));
        enumDecl.Cases.Add(codeCase);
        return EmitReported(enumDecl, typeDatabase);
    }

    private static (string csOutput, string swiftOutput, BindingReport? report) EmitReported(EnumDecl enumDecl, TypeDatabase typeDatabase)
    {
        ReportCollector.Start(enumDecl.ModuleDecl!);
        try
        {
            var (csOutput, swiftOutput) = EmitEnum(enumDecl, typeDatabase);
            return (csOutput, swiftOutput, ReportCollector.Complete());
        }
        finally
        {
            ReportCollector.Reset();
        }
    }

    private static string TryGetBody(string csOutput, string methodName)
    {
        var start = csOutput.IndexOf($"public bool {methodName}(", StringComparison.Ordinal);
        Assert.True(start >= 0, $"{methodName} is emitted");
        var end = csOutput.IndexOf("return true;", start, StringComparison.Ordinal);
        return csOutput.Substring(start, end - start);
    }

    private static TypeDatabase CreateTypeDatabaseWithArray(bool withBridgedContainers = false)
    {
        var typeDatabase = new TypeDatabase();
        var swiftModule = new ModuleTypeDatabase("Swift", "/usr/lib/swift/libswiftCore.dylib");
        swiftModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("Swift.Int"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.NIntType,
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Swift.Int"),
                MetadataAccessor = "$sSiMa",
                Flags = TypeRecordFlags.Frozen,
                Kind = TypeRecordKind.Struct
            });
        swiftModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("Swift.Array"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("Swift", "SwiftArray"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Swift.Array"),
                MetadataAccessor = "$sSaMa",
                Flags = TypeRecordFlags.RequiresMemoryManagement,
                Kind = TypeRecordKind.Struct
            });
        if (withBridgedContainers)
        {
            foreach (var (swiftName, csName, accessor, kindFlags) in new[]
            {
                ("Swift.String", "SwiftString", "$sSSMa", TypeRecordFlags.Frozen),
                ("Swift.Dictionary", "SwiftDictionary", "$sSDMa", TypeRecordFlags.RequiresMemoryManagement),
                ("Swift.Set", "SwiftSet", "$sShMa", TypeRecordFlags.RequiresMemoryManagement),
            })
            {
                swiftModule.RegisterType(
                    SwiftTypeName.FromModuleQualifiedName(swiftName),
                    new TypeRecord
                    {
                        CSharpTypeName = CSharpTypeName.FromNamespaceAndName("Swift", csName),
                        SwiftTypeName = SwiftTypeName.FromModuleQualifiedName(swiftName),
                        MetadataAccessor = accessor,
                        Flags = kindFlags,
                        Kind = TypeRecordKind.Struct
                    });
            }
        }
        typeDatabase.AddModuleDatabase(swiftModule);
        typeDatabase.AddModuleDatabase(new ModuleTypeDatabase("TestModule", "/tmp/TestModule.dylib"));
        return typeDatabase;
    }

    private static TypeDatabase CreateTypeDatabaseWithObjCClass(bool withOptional = false)
    {
        var typeDatabase = CreateTypeDatabase(withOptional);
        var foundation = new ModuleTypeDatabase("Foundation", "/System/Library/Frameworks/Foundation.framework/Foundation");
        foundation.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("Foundation.NSObject"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("Foundation", "NSObject"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Foundation.NSObject"),
                MetadataAccessor = string.Empty,
                Flags = TypeRecordFlags.ObjCBridged | TypeRecordFlags.RequiresMemoryManagement,
                Kind = TypeRecordKind.Class
            });
        typeDatabase.AddModuleDatabase(foundation);
        return typeDatabase;
    }

    private static TypeDatabase CreateTypeDatabaseWithObjCBridgeableUrl()
    {
        var typeDatabase = CreateTypeDatabaseWithArray(withBridgedContainers: true);
        var foundation = new ModuleTypeDatabase("Foundation", "/System/Library/Frameworks/Foundation.framework/Foundation");
        foundation.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("Foundation.URL"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("Foundation", "NSUrl"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Foundation.URL"),
                MetadataAccessor = "$s10Foundation3URLVMa",
                NativeTypeName = CSharpTypeName.FromNamespaceAndName("Foundation", "NSUrl"),
                Flags = TypeRecordFlags.ObjCBridgeable | TypeRecordFlags.RequiresMemoryManagement,
                Kind = TypeRecordKind.Struct
            });
        typeDatabase.AddModuleDatabase(foundation);
        return typeDatabase;
    }

    [Fact]
    public void Emit_EnumWithAbsentApplePayload_WithdrawsTryGetAndReportsRow()
    {
        // A payload case whose associated value is an Apple-framework type absent from the .NET
        // surface (the UIWindowLevel shape: a StaticConstants type used as a value payload) cannot be
        // reconstructed — its `out UIKit.UIWindowLevel value` would be a CS0234/CS0721 dangling
        // reference. The TryGet accessor must be withdrawn AND the withdrawal reported. A sibling
        // Int-payload case proves the enum still went class-based and the TryGet path ran.
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("WindowConfig", moduleDecl, isFrozen: true);

        var windowCase = CreateCase("window");
        windowCase.AssociatedValues.Add(new NamedTypeSpec("UIKit.UIWindowLevel"));
        enumDecl.Cases.Add(windowCase);
        var codeCase = CreateCase("code");
        codeCase.AssociatedValues.Add(new NamedTypeSpec("Swift.Int"));
        enumDecl.Cases.Add(codeCase);
        enumDecl.Cases.Add(CreateCase("none"));

        using var surface = InstallAbsentAppleSurface("UIKit", "UIWindowLevel");
        ReportCollector.Start(moduleDecl);
        BindingReport? report;
        string csOutput;
        try
        {
            (csOutput, _) = EmitEnum(enumDecl, typeDatabase);
            report = ReportCollector.Complete();
        }
        finally
        {
            ReportCollector.Reset();
        }

        // The absent-payload accessor is withdrawn; the sibling Int-payload accessor still emits.
        Assert.DoesNotContain("TryGetWindow", csOutput);
        Assert.Contains("TryGetCode", csOutput);
        // The withdrawal is reported as an absent-framework-type skip, not silently dropped.
        Assert.NotNull(report);
        Assert.Contains(report!.SkippedItems, i =>
            i.Name == "TryGetWindow" && i.Reason == SkipReason.AbsentFrameworkType);
    }

    [Fact]
    public void Emit_EnumWithAbsentAppleTupleElement_WithdrawsTryGetAndReportsRow()
    {
        // Parity for the tuple TryGet path: a tuple element that is an absent Apple type can't be
        // reconstructed, so the whole accessor is withdrawn and reported. Run ahead of the
        // ObjC-bridge skip so an absent Apple type reports as AbsentFrameworkType rather than being
        // dropped as an unsupported bridge. A clean tuple sibling proves the tuple path ran.
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Layout", moduleDecl, isFrozen: true);

        var pairCase = CreateCase("pair");
        pairCase.AssociatedValues.Add(new TupleTypeSpec(new List<TypeSpec>
        {
            new NamedTypeSpec("UIKit.UIWindowLevel"),
            new NamedTypeSpec("Swift.Int")
        }));
        enumDecl.Cases.Add(pairCase);
        var okCase = CreateCase("ok");
        okCase.AssociatedValues.Add(new TupleTypeSpec(new List<TypeSpec>
        {
            new NamedTypeSpec("Swift.Int"),
            new NamedTypeSpec("Swift.Bool")
        }));
        enumDecl.Cases.Add(okCase);
        enumDecl.Cases.Add(CreateCase("none"));

        using var surface = InstallAbsentAppleSurface("UIKit", "UIWindowLevel");
        ReportCollector.Start(moduleDecl);
        BindingReport? report;
        string csOutput;
        try
        {
            (csOutput, _) = EmitEnum(enumDecl, typeDatabase);
            report = ReportCollector.Complete();
        }
        finally
        {
            ReportCollector.Reset();
        }

        Assert.DoesNotContain("TryGetPair", csOutput);
        Assert.Contains("TryGetOk", csOutput);
        Assert.NotNull(report);
        Assert.Contains(report!.SkippedItems, i =>
            i.Name == "TryGetPair" && i.Reason == SkipReason.AbsentFrameworkType);
    }

    [Fact]
    public void Emit_EnumWithAssociatedValueCaseAndMatchingStaticProperty_SkipsDuplicateStaticProperty()
    {
        // A STATIC property colliding with a case-constructor name keeps the pre-existing
        // drop-as-DuplicateSignature handling. The FB-1 instance-property recovery
        // (Emit_EnumWithAssociatedValueCaseAndCollidingInstanceProperty_RecoversPropertyWithValueSuffix)
        // is deliberately scoped to instance accessors — the reported collisions are all instance,
        // and static recovery has no runtime coverage — so the static side still fails closed.
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("PlaybackMode", moduleDecl, isFrozen: true);

        var pausedCase = CreateCase("paused");
        pausedCase.AssociatedValues.Add(new NamedTypeSpec("Swift.Int"));
        enumDecl.Cases.Add(pausedCase);

        enumDecl.Properties.Add(CreateStaticIntProperty("paused", enumDecl, moduleDecl));
        enumDecl.Properties.Add(CreateStaticIntProperty("active", enumDecl, moduleDecl));

        var (csOutput, _) = EmitEnum(enumDecl, typeDatabase);

        Assert.Contains("public static unsafe PlaybackMode Paused(", csOutput);
        Assert.Contains("public static int Active", csOutput);
        Assert.DoesNotContain("public static int Paused", csOutput);
        // The static side is dropped, NOT recovered under a Value suffix (that path is instance-only).
        Assert.DoesNotContain("PausedValue", csOutput);
    }

    [Fact]
    public void Emit_EnumWithAssociatedValueCaseAndCollidingInstanceProperty_RecoversPropertyWithValueSuffix()
    {
        // FB-1: Swift legally allows an enum case and a same-named INSTANCE computed property
        // (e.g. SharePhoto.Source's `.image` case + an `image` accessor that reads the payload out
        // of self). Both project to the C# identifier `Image`; a property and the case-factory
        // METHOD sharing a name is a CS0102 duplicate, so the property was previously dropped as a
        // DuplicateSignature. The property side is now disambiguated with the Value suffix
        // (Image -> ImageValue) while the case factory keeps the bare `Image` name.
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("ShareSource", moduleDecl, isFrozen: true);

        var imageCase = CreateCase("image");
        imageCase.AssociatedValues.Add(new NamedTypeSpec("Swift.Int"));
        enumDecl.Cases.Add(imageCase);
        enumDecl.Cases.Add(CreateCase("empty"));

        // Colliding instance computed property `image` (projects to `Image`).
        enumDecl.Properties.Add(CreateInstanceIntProperty("image", enumDecl, moduleDecl));
        // Non-colliding instance property must keep its natural name.
        enumDecl.Properties.Add(CreateInstanceIntProperty("weight", enumDecl, moduleDecl));

        var (csOutput, _) = EmitEnum(enumDecl, typeDatabase);

        // The case factory keeps the bare name. This guards the FB-1 trap: routing the rename
        // through the shared propertyRenames dict would rename the CASE too, turning the factory
        // into ImageValue(...) and re-creating the collision one level down.
        Assert.Contains("ShareSource Image(", csOutput);
        // The colliding property is RECOVERED under the Value-suffixed name, not dropped.
        Assert.Contains("ImageValue", csOutput);
        // Non-colliding property keeps its natural name (no gratuitous suffix).
        Assert.Contains("Weight", csOutput);
        Assert.DoesNotContain("WeightValue", csOutput);
    }

    [Fact]
    public void Emit_GenericEnum_WithheldFactoryKeepsTypeAndPayloadSizeAccessor()
    {
        // A generic enum's payload-case constructor is never
        // exported as a callable function symbol — `nm -gU` of the built framework shows only the
        // `…mlFWC` case-descriptor DATA, not an `…mlF` function. The previous emission imported that
        // dangling symbol via `{Enum}_PInvoke.PInvoke_{Case}`, so the static factory threw
        // EntryPointNotFoundException on first call. The generator now FAILS CLOSED: it skips the C#
        // factory and emits a loud "Unsupported" member comment instead. The generic TYPE, its
        // `_PInvoke` metadata helper, and the TryGet payload extractor (for natively-constructed
        // values) are unaffected and still emit. Correct metadata-aware factory routing remains future work.
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("ValueProviderStorage", moduleDecl, isFrozen: true);
        enumDecl.GenericParameters.Add(new GenericArgumentDecl(
            "τ_0_0",
            "T",
            new List<GenericParameterConformance>(),
            new List<GenericParameterConformance>()));

        var boxedCase = CreateCase("boxed");
        boxedCase.AssociatedValues.Add(new NamedTypeSpec("τ_0_0"));
        enumDecl.Cases.Add(boxedCase);

        var (csOutput, _) = EmitEnum(enumDecl, typeDatabase);

        // The generic type itself still emits. T has no protocol conformances, so the ISwiftObject
        // seed is dropped — blittable instantiations like ValueProviderStorage<float> compile.
        Assert.Contains("public partial class ValueProviderStorage<T> : ISwiftObject, ISwiftStruct, IDisposable", csOutput);
        Assert.DoesNotContain("ValueProviderStorage<T> : ISwiftObject, ISwiftStruct, IDisposable where", csOutput);
        // The _PInvoke helper class still emits — the metadata/TryGet path needs PInvoke_getMetadata.
        Assert.Contains("internal static unsafe partial class ValueProviderStorage_PInvoke", csOutput);

        // Fail closed: the dangling payload-case factory and its P/Invoke are NOT emitted.
        Assert.DoesNotContain("public static unsafe ValueProviderStorage<T> Boxed(", csOutput);
        Assert.DoesNotContain("PInvoke_Boxed", csOutput);
        // Instead, a loud Unsupported member comment marks the skipped factory.
        Assert.Contains("// Unsupported: method 'Boxed'", csOutput);

        // The eager helper-PInvoke field initializer must be emitted. The PInvoke call is
        // wrapped in TypeMetadata.RegisterAndGetSize so RunClassConstructor → static field
        // init populates both TypeMetadata.Cache AND the NewFromPayloadDispatcher factory
        // (via NewFromPayloadCore), avoiding reflection for MarshalFromSwift on closed
        // generic instantiations.
        Assert.Contains(
            "static nuint _payloadSize = TypeMetadata.RegisterAndGetSize(typeof(ValueProviderStorage<T>), ValueProviderStorage_PInvoke.PInvoke_getMetadata(TypeMetadataRequest.Complete,",
            csOutput);
        Assert.Contains("NewFromPayloadCore", csOutput);
        // The Mono-JIT-crashing form must NEVER appear for generic enums.
        Assert.DoesNotContain(
            "static nuint _payloadSize = SwiftObjectHelper<ValueProviderStorage<T>>",
            csOutput);
        // The historical lazy workaround must be gone.
        Assert.DoesNotContain("_payloadSizeLazy", csOutput);
        Assert.DoesNotContain("global::System.Lazy<nuint>", csOutput);
    }

    [Fact]
    public void Emit_ModuleInternalEnum_FailsClosedOnPayloadCaseFactory()
    {
        // A `@usableFromInline internal` enum's payload-case factory has no route to the native
        // case constructor. The wrapper module cannot name the enum's module-qualified path, so
        // the @_cdecl wrapper declines it; and the case constructor is never an exported function
        // (the built framework exports only the `…mlFWC` case-descriptor DATA), so the remaining
        // direct-CallConvSwift path would import a symbol that does not exist. Emitting the
        // factory anyway leaves a P/Invoke referencing a wrapper symbol nothing defines —
        // SWIFTBIND108 catches it and aborts generation for the whole library. The generator must
        // fail closed HERE, at the factory, so the C# reference is never written in the first
        // place.
        var typeDatabase = CreateXCFrameworkTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("TokenQueue", moduleDecl, isFrozen: true);
        enumDecl.IsModuleInternal = true;

        var payloadCase = CreateCase("boxed");
        payloadCase.AssociatedValues.Add(new NamedTypeSpec("Swift.Int"));
        enumDecl.Cases.Add(payloadCase);

        var (csOutput, _) = EmitEnum(enumDecl, typeDatabase);

        // No factory, and no P/Invoke for it — the two halves of the dangling reference.
        Assert.DoesNotContain("public static unsafe TokenQueue Boxed(", csOutput);
        Assert.DoesNotContain("PInvoke_Boxed", csOutput);
        Assert.DoesNotContain("SBW_TokenQueue_boxed", csOutput);
        // The skip is loud, not silent.
        Assert.Contains("// Unsupported: method 'Boxed'", csOutput);
    }

    [Fact]
    public void Emit_EnumNestedInInternalParent_RefusesThePayloadFactoryAndImportsMetadataDirectly()
    {
        // Same unnameable-path defect reached through the enclosing type: the enum's OWN
        // IsModuleInternal is false, so a check that reads only the enum's flag lets the factory
        // emit — but the wrapper module still cannot spell `Outer.Inner` when `Outer` is internal.
        // This is the shape that makes the module-internal check have to walk the parent chain
        // rather than read one flag.
        var typeDatabase = CreateXCFrameworkTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var outerDecl = CreateEnumDecl("Parser", moduleDecl, isFrozen: true);
        outerDecl.IsModuleInternal = true;

        var enumDecl = CreateEnumDecl("State", moduleDecl, isFrozen: true);
        enumDecl.ParentDecl = outerDecl;
        // The enum itself is public — only its enclosing type is internal.
        Assert.False(enumDecl.IsModuleInternal);

        var payloadCase = CreateCase("boxed");
        payloadCase.AssociatedValues.Add(new NamedTypeSpec("Swift.Int"));
        enumDecl.Cases.Add(payloadCase);

        var (csOutput, _) = EmitEnum(enumDecl, typeDatabase);

        Assert.DoesNotContain("public static unsafe State Boxed(", csOutput);
        Assert.DoesNotContain("PInvoke_Boxed", csOutput);
        Assert.Contains("// Unsupported: method 'Boxed'", csOutput);

        // Metadata accessor routes to the dylib's CallConvSwift accessor…
        Assert.Contains("static TypeMetadata ISwiftObject.GetTypeMetadata() => PInvoke_getMetadata();", csOutput);
        // …never a cdecl SBW_GetMetadata_ wrapper symbol, and no Cdecl-first fallback pair.
        Assert.DoesNotContain("SBW_GetMetadata_", csOutput);
        Assert.DoesNotContain("PInvoke_getMetadata_fallback", csOutput);
        // …and that accessor import passes the metadata request.
        var accessor = Assert.Single(MetadataAccessorImportAudit.Find(csOutput));
        Assert.True(accessor.PassesRequest, accessor.ToString());
    }

    [Fact]
    public void Emit_PublicEnumInPublicParent_StillEmitsPayloadCaseFactory()
    {
        // Discrimination guard: the fail-closed arms above must key on the enum being
        // unnameable, not on "has a payload case". An ordinary public enum keeps its factory.
        var typeDatabase = CreateXCFrameworkTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Node", moduleDecl, isFrozen: true);

        var payloadCase = CreateCase("boxed");
        payloadCase.AssociatedValues.Add(new NamedTypeSpec("Swift.Int"));
        enumDecl.Cases.Add(payloadCase);

        var (csOutput, _) = EmitEnum(enumDecl, typeDatabase);

        Assert.Contains("Boxed(", csOutput);
        Assert.DoesNotContain("// Unsupported: method 'Boxed'", csOutput);
    }

    [Fact]
    public void Emit_SimpleEnumNestedInModuleInternalParent_SkipsMetadataRegistration()
    {
        // The enclosing-internal gate reaches the SIMPLE-enum metadata path too. A public
        // no-payload enum whose enclosing type is internal cannot be spelled by the wrapper
        // module, so EnumHandler discards its Swift @_cdecl metadata wrapper. The C# side must
        // consult the SAME "can wrapper source spell this type?" predicate and skip
        // RecordSimpleEnumMetadata — otherwise the module initializer plans a
        // [DllImport(EntryPoint="SBW_GetMetadata_...")] against a symbol the discarded wrapper
        // never defines, and the wrapper-symbol integrity gate fail-closes the module.
        var typeDatabase = CreateXCFrameworkTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var outerDecl = CreateEnumDecl("Parser", moduleDecl, isFrozen: true);
        outerDecl.IsModuleInternal = true;

        var enumDecl = CreateEnumDecl("Mode", moduleDecl, isFrozen: true);
        enumDecl.ParentDecl = outerDecl;
        // The enum itself is public — only its enclosing type is internal.
        Assert.False(enumDecl.IsModuleInternal);
        enumDecl.Cases.Add(CreateCase("fast"));
        enumDecl.Cases.Add(CreateCase("slow"));

        var (_, _, emissionCtx) = EmitEnumWithContext(enumDecl, typeDatabase);

        // No simple-enum metadata recorded → the module initializer emits no dangling
        // SBW_GetMetadata_ DllImport for a symbol the discarded Swift wrapper never defines.
        Assert.Empty(emissionCtx.SimpleEnumMetadataRegistrations);
        Assert.Empty(emissionCtx.SimpleEnumCaseCodecRegistrations);
    }

    [Fact]
    public void Emit_CaseIdentityEnum_EmitsAndRecordsItsCaseCodec()
    {
        // A simple enum crossing by case identity gets the four codec functions in its wrapper and
        // a registration the module initializer turns into SimpleEnumCaseCodecs.Register, so the
        // runtime moves the enum through Swift memory by case, not by tag.
        var typeDatabase = CreateXCFrameworkTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Mode", moduleDecl, isFrozen: false);
        enumDecl.Cases.Add(CreateCase("fast"));
        enumDecl.Cases.Add(CreateCase("slow"));

        var (_, swift, emissionCtx) = EmitEnumWithContext(enumDecl, typeDatabase);

        var registration = Assert.Single(emissionCtx.SimpleEnumCaseCodecRegistrations);
        var metadata = Assert.Single(emissionCtx.SimpleEnumMetadataRegistrations);
        Assert.Equal(metadata.MetadataSymbol, registration.MetadataSymbol);
        var symbols = SimpleEnumCrossing.CaseCodecSymbols(registration.MetadataSymbol);
        foreach (var symbol in new[] { symbols.Load, symbols.Store, symbols.LoadOptional, symbols.StoreOptional })
            Assert.Contains($"@_cdecl(\"{symbol}\")", swift);
        Assert.Contains("initializeMemory(as: Swift.Optional<__sbE>.self", swift);
        Assert.Contains("typealias __sbE = TestModule.Mode", swift);
    }

    [Fact]
    public void Emit_SimpleEnumInPublicParent_RecordsMetadataRegistration()
    {
        // Discrimination guard: a spellable public simple enum still records its metadata so
        // SwiftOptional<T> uses the enum's real Swift layout rather than the raw integer's.
        // The skip above must key on the enclosing type being internal, not on "is a simple enum".
        var typeDatabase = CreateXCFrameworkTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Mode", moduleDecl, isFrozen: true);
        enumDecl.Cases.Add(CreateCase("fast"));
        enumDecl.Cases.Add(CreateCase("slow"));

        var (_, _, emissionCtx) = EmitEnumWithContext(enumDecl, typeDatabase);

        Assert.NotEmpty(emissionCtx.SimpleEnumMetadataRegistrations);
    }

    [Theory]
    [InlineData("Swift.Hashable", "global::Swift.ISwiftHashable")]
    [InlineData("Swift.Equatable", "global::Swift.ISwiftEquatable")]
    [InlineData("Swift.Comparable", "global::Swift.ISwiftComparable")]
    public void Emit_SimpleEnumWithStdlibConformance_RecordsConformanceRegistration(
        string swiftProtocol, string expectedMarkerInterface)
    {
        // Metadata alone is not enough to build a witness table: a Set<Enum> element or a
        // [Enum: V] key also needs the conformance descriptor. A C# enum can supply neither
        // through the ISwiftObject lane, so the emitter records the descriptor symbol for the
        // module initializer to declare.
        var typeDatabase = CreateXCFrameworkTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Mode", moduleDecl, isFrozen: true);
        enumDecl.RawValueTypeName = "Int";
        enumDecl.Cases.Add(CreateCase("fast"));
        enumDecl.Cases.Add(CreateCase("slow"));
        enumDecl.Conformances.Add(new TypeConformance(
            enumDecl.SwiftTypeName,
            SwiftTypeName.FromModuleQualifiedName(swiftProtocol),
            "$s10TestModule4ModeOSHAAMc"));

        var (_, _, emissionCtx) = EmitEnumWithContext(enumDecl, typeDatabase);

        var registration = Assert.Single(emissionCtx.SimpleEnumConformanceRegistrations);
        Assert.Equal("Mode", registration.CSharpTypeName);
        Assert.Equal(expectedMarkerInterface, registration.ProtocolInterface);
        Assert.Equal("$s10TestModule4ModeOSHAAMc", registration.ConformanceSymbol);
        // The descriptor is exported by the module's OWN library, not the @_cdecl wrapper
        // library that carries the metadata accessor.
        Assert.Equal("/tmp/TestModule.dylib", registration.LibraryName);
        Assert.NotEqual(typeDatabase.AsyncLibraryName, registration.LibraryName);
    }

    [Fact]
    public void Emit_SimpleEnumWithoutConformances_RecordsNoConformanceRegistration()
    {
        // Discrimination guard: recording must key on a declared conformance, not on
        // "is a simple enum" — a raw-value enum that conforms to nothing has no descriptor
        // symbol to declare.
        var typeDatabase = CreateXCFrameworkTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Mode", moduleDecl, isFrozen: true);
        enumDecl.RawValueTypeName = "Int";
        enumDecl.Cases.Add(CreateCase("fast"));
        enumDecl.Cases.Add(CreateCase("slow"));

        var (_, _, emissionCtx) = EmitEnumWithContext(enumDecl, typeDatabase);

        Assert.NotEmpty(emissionCtx.SimpleEnumMetadataRegistrations);
        Assert.Empty(emissionCtx.SimpleEnumConformanceRegistrations);
    }

    [Fact]
    public void Emit_SimpleEnumWithNonRuntimeProtocolConformance_RecordsNoConformanceRegistration()
    {
        // Only the runtime-owned marker interfaces are declarable this way. An arbitrary
        // protocol's C# interface may not even be emitted for this module, and the enum would
        // not implement it in any case — declaring one would emit an unresolvable typeof().
        var typeDatabase = CreateXCFrameworkTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Mode", moduleDecl, isFrozen: true);
        enumDecl.RawValueTypeName = "Int";
        enumDecl.Cases.Add(CreateCase("fast"));
        enumDecl.Conformances.Add(new TypeConformance(
            enumDecl.SwiftTypeName,
            SwiftTypeName.FromModuleQualifiedName("TestModule.Describable"),
            "$s10TestModule4ModeOAA11DescribableAAMc"));

        var (_, _, emissionCtx) = EmitEnumWithContext(enumDecl, typeDatabase);

        Assert.Empty(emissionCtx.SimpleEnumConformanceRegistrations);
    }

    [Fact]
    public void Emit_SimpleEnumWithUnlocatedConformance_RecordsNoConformanceRegistration()
    {
        // The parser leaves the descriptor symbol empty when it could not locate the
        // conformance in the binary. Declaring an empty symbol would emit a registration the
        // runtime can only fail to load.
        var typeDatabase = CreateXCFrameworkTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Mode", moduleDecl, isFrozen: true);
        enumDecl.RawValueTypeName = "Int";
        enumDecl.Cases.Add(CreateCase("fast"));
        enumDecl.Conformances.Add(new TypeConformance(
            enumDecl.SwiftTypeName,
            SwiftTypeName.FromModuleQualifiedName("Swift.Hashable"),
            string.Empty));

        var (_, _, emissionCtx) = EmitEnumWithContext(enumDecl, typeDatabase);

        Assert.Empty(emissionCtx.SimpleEnumConformanceRegistrations);
    }

    [Fact]
    public void Emit_NestedSimpleEnumWithConformance_RecordsParentQualifiedTypeName()
    {
        // The shipped shape is nested (a Kind enum inside a public struct). The registered
        // typeof() must name the enum through its enclosing type, or the module initializer
        // emits a typeof(Kind) that does not resolve at namespace scope.
        var typeDatabase = CreateXCFrameworkTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Kind", moduleDecl, isFrozen: true);
        enumDecl.RawValueTypeName = "Int";
        enumDecl.Cases.Add(CreateCase("first"));
        enumDecl.Conformances.Add(new TypeConformance(
            enumDecl.SwiftTypeName,
            SwiftTypeName.FromModuleQualifiedName("Swift.Hashable"),
            "$s10TestModule6HandleV4KindOSHAAMc"));

        var csOutput = new StringWriter();
        var swiftOutput = new StringWriter();
        var handler = new EnumHandler(new NullLogger<EnumHandler>());
        var env = handler.Marshal(enumDecl, typeDatabase);
        var emissionCtx = new ModuleEmissionContext();
        emissionCtx.PushTypeNesting("Handle");
        handler.Emit(new CSharpWriter(csOutput), new SwiftWriter(swiftOutput), env,
            new Conductor(new NullLoggerFactory()),
            new TypeHandlerContext(null, new(), null, EmissionContext: emissionCtx));
        emissionCtx.PopTypeNesting();

        var registration = Assert.Single(emissionCtx.SimpleEnumConformanceRegistrations);
        Assert.Equal("Handle.Kind", registration.CSharpTypeName);
    }

    [Fact]
    public void Emit_SimpleEnumNestedInModuleInternalParent_RecordsNoConformanceRegistration()
    {
        // The conformance registration rides the same spellability gate as the metadata
        // registration: without registered metadata a witness table cannot be built anyway,
        // so declaring the descriptor alone would be dead weight.
        var typeDatabase = CreateXCFrameworkTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var outerDecl = CreateEnumDecl("Parser", moduleDecl, isFrozen: true);
        outerDecl.IsModuleInternal = true;

        var enumDecl = CreateEnumDecl("Mode", moduleDecl, isFrozen: true);
        enumDecl.ParentDecl = outerDecl;
        enumDecl.RawValueTypeName = "Int";
        enumDecl.Cases.Add(CreateCase("fast"));
        enumDecl.Conformances.Add(new TypeConformance(
            enumDecl.SwiftTypeName,
            SwiftTypeName.FromModuleQualifiedName("Swift.Hashable"),
            "$s10TestModule4ModeOSHAAMc"));

        var (_, _, emissionCtx) = EmitEnumWithContext(enumDecl, typeDatabase);

        Assert.Empty(emissionCtx.SimpleEnumMetadataRegistrations);
        Assert.Empty(emissionCtx.SimpleEnumConformanceRegistrations);
    }

    [Fact]
    public void Emit_PayloadEnumInPublicParent_UsesCdeclMetadataWrapperWithFallback()
    {
        // Discrimination guard: a spellable public payload enum keeps the Cdecl-first metadata
        // wrapper (SBW_GetMetadata_) plus the CallConvSwift dylib fallback. The CallConvSwift-only
        // routing above must key on the enclosing type being internal, not on "has a payload case".
        var typeDatabase = CreateXCFrameworkTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("State", moduleDecl, isFrozen: true);
        var payloadCase = CreateCase("boxed");
        payloadCase.AssociatedValues.Add(new NamedTypeSpec("Swift.Int"));
        enumDecl.Cases.Add(payloadCase);

        var (csOutput, _) = EmitEnum(enumDecl, typeDatabase);

        Assert.Contains("SBW_GetMetadata_", csOutput);
        Assert.Contains("PInvoke_getMetadata_fallback", csOutput);
        // The fallback imports the dylib's Swift accessor, so it passes the metadata request.
        var fallback = Assert.Single(MetadataAccessorImportAudit.Find(csOutput));
        Assert.True(fallback.PassesRequest, fallback.ToString());
    }

    [Fact]
    public void Emit_StaticallyMergedSource_SolePathMetadataAccessor_BindsTheWrapper()
    {
        // When the source framework's native is a static `ar` archive, it is force-loaded into the
        // wrapper and dropped from every consumer reference and pack site — so its own library name
        // resolves to nothing at run time. This accessor is the SOLE path to the type's metadata
        // (the enclosing-internal gate discards the @_cdecl wrapper, so there is no recovery arm),
        // which makes naming the dropped library an unconditional DllNotFoundException on first use.
        var typeDatabase = CreateXCFrameworkTypeDatabase();
        typeDatabase.StaticallyMergedModules = ImmutableHashSet.Create("TestModule");
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var outerDecl = CreateEnumDecl("Parser", moduleDecl, isFrozen: true);
        outerDecl.IsModuleInternal = true;

        var enumDecl = CreateEnumDecl("State", moduleDecl, isFrozen: true);
        enumDecl.ParentDecl = outerDecl;
        var payloadCase = CreateCase("boxed");
        payloadCase.AssociatedValues.Add(new NamedTypeSpec("Swift.Int"));
        enumDecl.Cases.Add(payloadCase);

        var (csOutput, _) = EmitEnum(enumDecl, typeDatabase);

        Assert.Equal("TestModuleSwiftBindings", LibraryImportedBy(csOutput, "PInvoke_getMetadata"));
    }

    [Fact]
    public void Emit_DynamicSource_SolePathMetadataAccessor_BindsTheSourceLibrary()
    {
        // The discrimination guard for the test above, and the shape of every ordinary binding:
        // a dynamic source ships its own dylib and exports its own mangled accessor. The wrapper
        // defines only SBW_/SBSW_ symbols, so redirecting here would turn a working import into an
        // EntryPointNotFoundException. The redirect must be inert without a static-merge fact.
        var typeDatabase = CreateXCFrameworkTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var outerDecl = CreateEnumDecl("Parser", moduleDecl, isFrozen: true);
        outerDecl.IsModuleInternal = true;

        var enumDecl = CreateEnumDecl("State", moduleDecl, isFrozen: true);
        enumDecl.ParentDecl = outerDecl;
        var payloadCase = CreateCase("boxed");
        payloadCase.AssociatedValues.Add(new NamedTypeSpec("Swift.Int"));
        enumDecl.Cases.Add(payloadCase);

        var (csOutput, _) = EmitEnum(enumDecl, typeDatabase);

        Assert.Equal("/tmp/TestModule.dylib", LibraryImportedBy(csOutput, "PInvoke_getMetadata"));
    }

    [Fact]
    public void Emit_StaticallyMergedSource_MetadataFallbackArm_KeepsNamingTheSourceLibrary()
    {
        // The deliberate exclusion. The fallback import is reached ONLY from the
        // catch (DllNotFoundException) / catch (EntryPointNotFoundException) around the
        // wrapper-bound SBW_GetMetadata_ primary — i.e. exactly when the wrapper is missing — so
        // trying the source's own native is the recovery the arm exists to perform. Redirecting it
        // to the wrapper would make both arms name the same library, deleting a recovery path while
        // appearing to fix something. Only imports that are the SOLE path to their symbol move.
        var typeDatabase = CreateXCFrameworkTypeDatabase();
        typeDatabase.StaticallyMergedModules = ImmutableHashSet.Create("TestModule");
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("State", moduleDecl, isFrozen: true);
        var payloadCase = CreateCase("boxed");
        payloadCase.AssociatedValues.Add(new NamedTypeSpec("Swift.Int"));
        enumDecl.Cases.Add(payloadCase);

        var (csOutput, _) = EmitEnum(enumDecl, typeDatabase);

        Assert.Equal(
            "/tmp/TestModule.dylib", LibraryImportedBy(csOutput, "PInvoke_getMetadata_fallback"));
        // …and the primary it recovers from is still the wrapper-bound cdecl thunk, so the two arms
        // stay genuinely different libraries.
        Assert.Contains("SBW_GetMetadata_", csOutput);
    }

    [Fact]
    public void Emit_NoStaticMerge_ProducesByteIdenticalOutputWhateverOtherModulesWereMerged()
    {
        // The load-bearing safety property of the static-merge redirect, asserted on whole emitted
        // output rather than argued: with this module absent from the merged set, emission is
        // byte-for-byte what it is today. Both halves matter — the default database is the exact
        // configuration every other test in this file (and every dynamic-source binding) runs
        // under, and the unrelated-member case proves membership is keyed per module rather than
        // acting as a global "a static merge happened somewhere" mode.
        static string Emit(ImmutableHashSet<string>? merged)
        {
            var typeDatabase = CreateXCFrameworkTypeDatabase();
            if (merged != null)
                typeDatabase.StaticallyMergedModules = merged;

            var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
            var enumDecl = CreateEnumDecl("State", moduleDecl, isFrozen: true);
            var payloadCase = CreateCase("boxed");
            payloadCase.AssociatedValues.Add(new NamedTypeSpec("Swift.Int"));
            enumDecl.Cases.Add(payloadCase);
            enumDecl.Cases.Add(CreateCase("idle"));

            var (csOutput, _) = EmitEnum(enumDecl, typeDatabase);
            return csOutput;
        }

        var today = Emit(null);

        Assert.Equal(today, Emit(ImmutableHashSet<string>.Empty));
        Assert.Equal(today, Emit(ImmutableHashSet.Create("SomeOtherModule")));
    }

    /// <summary>
    /// The library name on the <c>LibraryImport</c> attribute of the emitted extern
    /// <paramref name="pinvokeName"/>. Reads the attribute nearest above the declaration rather
    /// than string-matching a whole emitted block, so it stays honest about WHICH import carries
    /// which library when several externs differ only in that.
    /// </summary>
    private static string LibraryImportedBy(string csOutput, string pinvokeName)
    {
        var lines = csOutput.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            // "partial" pins this to the extern DECLARATION, never a call site that happens to sit
            // a few lines below some other extern's attribute.
            if (!lines[i].Contains(pinvokeName + "(", StringComparison.Ordinal)
                || !lines[i].Contains("partial", StringComparison.Ordinal))
                continue;

            for (var j = i; j >= 0 && j > i - 8; j--)
            {
                var marker = lines[j].IndexOf("LibraryImport(\"", StringComparison.Ordinal);
                if (marker < 0)
                    continue;

                var start = marker + "LibraryImport(\"".Length;
                var end = lines[j].IndexOf('"', start);
                return lines[j][start..end];
            }
        }

        Assert.Fail($"No LibraryImport found for P/Invoke '{pinvokeName}' in:\n{csOutput}");
        return string.Empty;
    }

    [Fact]
    public void Emit_GenericEnum_OsGated_ShortCircuitsHelperPInvokeAccessorBelowFloor()
    {
        // An OS-gated GENERIC enum keeps the eager RegisterAndGetSize initializer (NativeAOT relies on
        // the cctor populating the metadata cache AND NewFromPayloadDispatcher), but the native helper
        // metadata accessor MUST be short-circuited below the type's Swift @available floor. The static
        // cctor runs on the FIRST reference to the type — before the member-level runtime guard — so on
        // a host OS below the floor an unconditional accessor call resolves metadata that does not exist
        // and aborts uncatchably on Mono. Wrapping RegisterAndGetSize in the positive "is available"
        // condition makes a below-floor cctor leave the size 0 (never read — every member guard throws
        // PlatformNotSupportedException first), while a supported OS still registers eagerly.
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("ValueProviderStorage", moduleDecl, isFrozen: true);
        enumDecl.GenericParameters.Add(new GenericArgumentDecl(
            "τ_0_0",
            "T",
            new List<GenericParameterConformance>(),
            new List<GenericParameterConformance>()));
        enumDecl.AvailabilityAnnotations = new List<AvailabilityAnnotation>
        {
            new("iOS", "99.0", null, null, false, false, null, null)
        };

        var boxedCase = CreateCase("boxed");
        boxedCase.AssociatedValues.Add(new NamedTypeSpec("τ_0_0"));
        enumDecl.Cases.Add(boxedCase);

        var (csOutput, _) = EmitEnum(enumDecl, typeDatabase);

        // The registration call is preserved (eager on a supported OS) but guarded by the positive
        // availability condition, with a 0 fallback below the floor.
        Assert.Contains(
            "? TypeMetadata.RegisterAndGetSize(typeof(ValueProviderStorage<T>), ValueProviderStorage_PInvoke.PInvoke_getMetadata(TypeMetadataRequest.Complete,",
            csOutput);
        Assert.Contains(": (nuint)0;", csOutput);
        Assert.Contains("!global::System.OperatingSystem.IsOSPlatformVersionAtLeast(\"ios\", 99, 0)", csOutput);
        // The UNCONDITIONAL eager initializer (the cctor-time crash surface below floor) must be gone.
        Assert.DoesNotContain(
            "static nuint _payloadSize = TypeMetadata.RegisterAndGetSize(typeof(ValueProviderStorage<T>),",
            csOutput);
        // Generic gated types keep the eager-registration form, NOT the non-generic lazy property.
        Assert.DoesNotContain("_payloadSizeCache", csOutput);
    }

    [Fact]
    public void Emit_GenericEnum_ResolvesSugaredPayloadWhileWithholdingItsFactory()
    {
        // E.1 Apple-framework regression: the τ_0_0 case above only exercises the
        // source-compiled ABI shape that swift-api-digester emits for our BindingTests
        // fixtures. Apple framework ABI JSON (e.g. StoreKit2.VerificationResult<SignedType>)
        // encodes generic-parameter payloads with the SUGARED declarator name —
        // NamedTypeSpec("SignedType"), not NamedTypeSpec("τ_0_0"). That sugared shape
        // bypasses TypeSpecHelpers.IsGenericTypeParameter (length-≤3 simple-letter
        // shortlist) so GetCSharpTypeNameForEnumCase fell through to AnyType and
        // EmitTryGetMethod silently skipped — leaving VerificationResult<T> with
        // CaseTag + DebugDescription only and no payload extractor.
        //
        // The fix detects the Apple shape via the enum's own genericParams list
        // (matching SugaredTypeName / TypeName), so this test mirrors the τ_0_0
        // fixture but feeds the bare sugared name through the case payload.
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("VerificationResult", moduleDecl, isFrozen: true);
        enumDecl.GenericParameters.Add(new GenericArgumentDecl(
            "τ_0_0",
            "SignedType",
            new List<GenericParameterConformance>(),
            new List<GenericParameterConformance>()));

        var verifiedCase = CreateCase("verified");
        verifiedCase.AssociatedValues.Add(new NamedTypeSpec("SignedType"));
        enumDecl.Cases.Add(verifiedCase);
        enumDecl.Cases.Add(CreateCase("invalid"));

        var (csOutput, _) = EmitEnum(enumDecl, typeDatabase);

        // The TryGet method MUST emit and MUST use the resolved C# generic parameter
        // name (TSignedType) — not the AnyType fallback and not the raw "SignedType".
        Assert.Contains("public bool TryGetVerified([MaybeNullWhen(false)] out TSignedType value)", csOutput);
        // The bare-generic-parameter marshalling branch in EnumHandler.Marshalling.cs
        // must fire: class-T metadata-kind dispatch + dereference + adopt-the-copy
        // MarshalFromSwift (no explicit retain), vs non-class heap-alloc + InitializeWithCopy
        // + ownership-transfer cleanup. Without the marshalling-side gate change (dropping the
        // redundant IsGenericTypeParameter pre-check), the body would silently fall through to
        // the AnyType branch and emit MarshalFromSwift<global::Swift.AnyType>.
        Assert.Contains("var __value_meta = global::Swift.Runtime.TypeMetadata.GetTypeMetadataOrThrow<TSignedType>();", csOutput);
        Assert.Contains("__value_meta.Kind == global::Swift.Runtime.TypeMetadataKind.Class", csOutput);
        Assert.Contains("var __value_classPtr = *(IntPtr*)(enumCopy);", csOutput);
        // No explicit retain — MarshalFromSwift adopts the enum-copy's existing +1 (issue #40).
        Assert.DoesNotContain("global::Swift.Runtime.Arc.UnknownObjectRetain(__value_classPtr);", csOutput);
        Assert.DoesNotContain("global::Swift.Runtime.Arc.Retain(__value_classPtr);", csOutput);
        Assert.Contains("SwiftMarshal.MarshalFromSwift<TSignedType>(__value_classPtr)", csOutput);
        Assert.Contains("if (typeof(global::Swift.Runtime.ISwiftObject).IsAssignableFrom(typeof(TSignedType)))", csOutput);
        Assert.Contains("SwiftMarshal.MarshalExtractedPayloadValue<TSignedType>((void*)(enumCopy), __value_meta.Size)", csOutput);
        Assert.Contains("void* __value_heap = global::System.Runtime.InteropServices.NativeMemory.Alloc(__value_meta.Size);", csOutput);
        Assert.Contains("__value_meta.ValueWitnessTable->InitializeWithCopy(__value_heap, (void*)(enumCopy), __value_meta);", csOutput);
        Assert.Contains("SwiftMarshal.MarshalFromSwift<TSignedType>(new IntPtr(__value_heap))", csOutput);
        Assert.Contains("__value_meta.ValueWitnessTable->Destroy(__value_heap, __value_meta);", csOutput);
        Assert.Contains("global::System.Runtime.InteropServices.NativeMemory.Free(__value_heap);", csOutput);
        // The pre-fix stack-pointer shape (passing the stack buffer pointer to MarshalFromSwift) must not regress.
        Assert.DoesNotContain("SwiftMarshal.MarshalFromSwift<TSignedType>(new IntPtr(enumCopy))", csOutput);
        Assert.DoesNotContain("SwiftMarshal.MarshalFromSwift<TSignedType>(*(IntPtr*)(enumCopy))", csOutput);
        // AnyType must never leak into the TryGet signature for a generic-param payload —
        // that was the silent-skip symptom the sugared-name fix eliminates.
        Assert.DoesNotContain("out global::Swift.AnyType value", csOutput);

        // Fail closed: no constructable factory for the generic payload case (neither the resolved
        // TSignedType shape nor the AnyType shape the original sugared-name bug produced).
        Assert.DoesNotContain("VerificationResult<TSignedType> Verified", csOutput);
        Assert.DoesNotContain("public static unsafe VerificationResult<TSignedType> Verified(", csOutput);
        Assert.DoesNotContain("Verified(global::Swift.AnyType", csOutput);
        // A loud Unsupported member comment marks the skipped factory.
        Assert.Contains("// Unsupported: method 'Verified'", csOutput);
    }

    [Fact]
    public void Emit_UninhabitedCaselessEnum_EmitsValueEnum()
    {
        // A caseless enum with NO static members and NO nested types is a pure uninhabited
        // marker, not a namespace. A static-class projection can't be used as a type argument
        // (Action<T>, generic positions) or cast — CS0718/CS0721. It must emit as an empty
        // value enum so it is a real (int-backed) type that IS a legal type argument.
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Event", moduleDecl, isFrozen: true);
        // No cases, no members — a phantom/placeholder type.

        var (csOutput, _) = EmitEnum(enumDecl, typeDatabase);

        Assert.Contains("public enum Event", csOutput);
        // Must NOT be a static class (unusable as a type argument) or an opaque wrapper.
        Assert.DoesNotContain("static partial class Event", csOutput);
        Assert.DoesNotContain("ISwiftObject", csOutput);
        Assert.DoesNotContain("IDisposable", csOutput);
        Assert.DoesNotContain("SwiftSafeHandle", csOutput);
        Assert.DoesNotContain("_payload", csOutput);
    }

    [Fact]
    public void Emit_NamespaceEnum_WithStaticProperties_EmitsPropertiesInStaticClass()
    {
        // Caseless enums with static members must emit those members, not just nested types.
        // Real example: a caseless enum with static properties like commonCountryCodes, forceModalPresentation, etc.
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Constants", moduleDecl, isFrozen: true);
        // No cases — caseless enum
        enumDecl.Properties.Add(CreateStaticIntProperty("defaultTimeout", enumDecl, moduleDecl));

        var (csOutput, _) = EmitEnum(enumDecl, typeDatabase);

        Assert.Contains("public static partial class Constants", csOutput);
        // The property should be emitted (not dropped)
        Assert.Contains("DefaultTimeout", csOutput);
        // Should NOT contain ISwiftObject/IDisposable boilerplate
        Assert.DoesNotContain("ISwiftObject", csOutput);
        Assert.DoesNotContain("IDisposable", csOutput);
    }

    [Fact]
    public void Emit_NamespaceEnum_WithStaticMethods_PlumbsMethodsThroughConductor()
    {
        // Caseless enums with static methods route them through HandleBaseDecl.
        // Methods may silently fail resolution in test contexts (no full TypeDatabase),
        // but the path must not crash and the static class must still be correct.
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Utils", moduleDecl, isFrozen: true);
        // No cases — caseless enum with a static method
        enumDecl.Methods.Add(CreateVoidStaticMethod("reset", enumDecl, moduleDecl));

        var (csOutput, _) = EmitEnum(enumDecl, typeDatabase);

        Assert.Contains("public static partial class Utils", csOutput);
        Assert.DoesNotContain("ISwiftObject", csOutput);
        Assert.DoesNotContain("IDisposable", csOutput);
    }

    [Fact]
    public void Emit_NamespaceEnum_SkipsInstanceMembers()
    {
        // Instance members are invalid in a C# static class. While rare in practice
        // (swiftc allows them but no real library uses them), they must be filtered out.
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Config", moduleDecl, isFrozen: true);
        // No cases — caseless enum
        enumDecl.Properties.Add(CreateStaticIntProperty("maxRetries", enumDecl, moduleDecl));
        enumDecl.Properties.Add(CreateInstanceIntProperty("instanceProp", enumDecl, moduleDecl));

        var (csOutput, _) = EmitEnum(enumDecl, typeDatabase);

        Assert.Contains("public static partial class Config", csOutput);
        Assert.Contains("MaxRetries", csOutput);
        // Instance property must NOT appear in the static class
        Assert.DoesNotContain("InstanceProp", csOutput);
    }

    [Fact]
    public void Emit_NamespaceEnum_PreservesGenericParameters()
    {
        // Generic caseless enums must preserve type parameters and where clauses.
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Wrapper", moduleDecl, isFrozen: true);
        enumDecl.GenericParameters = new List<GenericArgumentDecl>
        {
            new GenericArgumentDecl("τ_0_0", "T", new(), new())
        };

        var (csOutput, _) = EmitEnum(enumDecl, typeDatabase);

        Assert.Contains("public static partial class Wrapper<T>", csOutput);
        // ISwiftObject appears in the where clause (constraint on T), not as an interface on the class
        Assert.DoesNotContain("IDisposable", csOutput);
        Assert.DoesNotContain("SwiftSafeHandle", csOutput);
    }

    [Fact]
    public void Emit_SingleCaseEnumNestedInGenericType_RecordsATypeSkipRow()
    {
        // `Box<Value>.Unit { case only }`: generic through its parent, so it never takes the C#
        // enum projection, and with one payload-free case it has zero runtime size. The refusal
        // used to run after the enum was recorded as emitted, which drops a type-skip row, so the
        // enum vanished with no row. It must be reported, naming the generic ancestor.
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var box = CreateEnumDecl("Box", moduleDecl, isFrozen: true);
        box.GenericParameters.Add(new GenericArgumentDecl("τ_0_0", "Value", new(), new()));
        var unit = CreateEnumDecl("Unit", moduleDecl, isFrozen: true);
        unit.SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.Box.Unit");
        unit.ParentDecl = box;
        unit.GenericParameters.Add(new GenericArgumentDecl("τ_0_0", "Value", new(), new()));
        unit.Cases.Add(CreateCase("only"));
        box.Types.Add(unit);

        var (csOutput, _, report) = EmitReported(unit, typeDatabase);

        Assert.DoesNotContain("class Unit", csOutput);
        var row = Assert.Single(report!.SkippedItems, i => i.Name.EndsWith("Unit", StringComparison.Ordinal));
        Assert.Equal(SkipReason.UnsupportedType, row.Reason);
        Assert.Contains("zero runtime size", row.Details);
        Assert.Contains("TestModule.Box", row.Details);
    }

    [Fact]
    public void Emit_NamespaceEnum_DoesNotEmitForNonZeroCaseEnum()
    {
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Direction", moduleDecl, isFrozen: true);
        enumDecl.Cases.Add(CreateCase("north"));

        var (csOutput, _) = EmitEnum(enumDecl, typeDatabase);

        // Single-case enum should NOT be emitted as static class
        Assert.DoesNotContain("static partial class Direction", csOutput);
    }

    private static TypeDatabase CreateTypeDatabase(bool withOptional = false)
    {
        var typeDatabase = new TypeDatabase();
        var swiftModule = new ModuleTypeDatabase("Swift", "/usr/lib/swift/libswiftCore.dylib");
        if (withOptional)
        {
            swiftModule.RegisterType(
                SwiftTypeName.FromModuleQualifiedName("Swift.Optional"),
                new TypeRecord
                {
                    CSharpTypeName = CSharpTypeName.FromNamespaceAndName("Swift", "SwiftOptional"),
                    SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Swift.Optional"),
                    MetadataAccessor = "$sSqMa",
                    Flags = TypeRecordFlags.RequiresMemoryManagement,
                    Kind = TypeRecordKind.Struct
                });
        }
        swiftModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("Swift.Int"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.NIntType,
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Swift.Int"),
                MetadataAccessor = "$sSiMa",
                Flags = TypeRecordFlags.Frozen,
                Kind = TypeRecordKind.Struct
            });
        swiftModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("Swift.Bool"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("System", "Boolean"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Swift.Bool"),
                MetadataAccessor = "$sSbMa",
                Flags = TypeRecordFlags.Frozen,
                Kind = TypeRecordKind.Struct
            });
        typeDatabase.AddModuleDatabase(swiftModule);
        typeDatabase.AddModuleDatabase(new ModuleTypeDatabase("TestModule", "/tmp/TestModule.dylib"));
        return typeDatabase;
    }

    /// <summary>
    /// A type database in XCFramework mode — i.e. one with a companion wrapper library, which is
    /// what <see cref="WrapperValidation.IsXCFrameworkMode"/> keys off. The wrapper-routing
    /// decisions only exist in this mode; on the Direct path there is no wrapper module to fail
    /// to name a type from.
    /// </summary>
    private static TypeDatabase CreateXCFrameworkTypeDatabase()
    {
        var typeDatabase = CreateTypeDatabase();
        typeDatabase.AsyncLibraryName = "TestModuleSwiftBindings";
        return typeDatabase;
    }

    // Installs a fixture Apple surface index in which {module}.{name} is a StaticConstants type — the
    // UIWindowLevel shape (a static-constants class) the surface-index verifier withdraws because no
    // Handle-bearing class can stand in for it. The returned scope must wrap the emission: the type is
    // deliberately NOT registered in the type database, so the on-demand ObjC-bridging synthesis reads
    // this surface, marks the record AbsentAppleProjection, and the withdrawal gate fires exactly as it
    // does in real generation. Registering the record directly would defeat the gate's own guard, which
    // only trips for a type absent from the direct DB lookup but synthesized as absent by the verifier.
    private static IDisposable InstallAbsentAppleSurface(string module, string name)
    {
        var entry = new AppleTypeSurfaceEntry(name, module, AppleTypeSurfaceKind.StaticConstants, null, false);
        var byFullName = new Dictionary<string, AppleTypeSurfaceEntry>(StringComparer.Ordinal)
        {
            [$"{module}.{name}"] = entry,
        };
        var byBareName = new Dictionary<string, AppleTypeSurfaceEntry>(StringComparer.Ordinal)
        {
            [name] = entry,
        };
        return AppleTypeSurfaceIndex.OverrideDefaultForTest(new AppleTypeSurfaceIndex(byFullName, byBareName));
    }

    private static EnumDecl CreateEnumDecl(string name, ModuleDecl moduleDecl, bool isFrozen)
    {
        return new EnumDecl
        {
            Name = name,
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"{moduleDecl.Name}.{name}"),
            MangledName = $"$s10TestModule{name.Length}{name}ON",
            Cases = new List<EnumCaseDecl>(),
            Properties = new List<PropertyDecl>(),
            Methods = new List<MethodDecl>(),
            Types = new List<TypeDecl>(),
            Operators = new List<OperatorDecl>(),
            Subscripts = new List<SubscriptDecl>(),
            GenericParameters = new List<GenericArgumentDecl>(),
            Conformances = new List<TypeConformance>(),
            ParentDecl = moduleDecl,
            ModuleDecl = moduleDecl,
            IsFrozen = isFrozen,
            MetadataAccessor = $"$s10TestModule{name.Length}{name}OMa"
        };
    }

    private static EnumCaseDecl CreateCase(string name)
    {
        return new EnumCaseDecl
        {
            Name = name,
            MangledName = $"$s10TestModule4CaseO{name}yA2CmFWC",
            AssociatedValues = new List<TypeSpec>(),
            ParentDecl = null,
            ModuleDecl = null
        };
    }

    private static OperatorDecl CreateOperator(string name, EnumDecl enumDecl, ModuleDecl moduleDecl)
    {
        return new OperatorDecl
        {
            Name = name,
            OperatorSymbol = name,
            Kind = OperatorKind.Binary,
            IsPrefix = false,
            UnderlyingMethod = new MethodDecl
            {
                Name = name,
                MangledName = $"$s10TestModule{enumDecl.Name}O{name}oiySbAC_ACtFZ",
                MethodType = MethodType.Static,
                IsConstructor = false,
                CSSignature = new List<ArgumentDecl>(),
                GenericParameters = new List<GenericArgumentDecl>(),
                ParentDecl = enumDecl,
                ModuleDecl = moduleDecl,
                Throws = false,
                IsAsync = false,
                IsSynthesizedAccessor = false
            },
            ParentDecl = enumDecl,
            ModuleDecl = moduleDecl
        };
    }

    private static MethodDecl CreateRawValueInitializer(EnumDecl enumDecl, ModuleDecl moduleDecl)
        => CreateTypedRawValueInitializer(enumDecl, moduleDecl, "Swift.Int");

    private static MethodDecl CreateTypedRawValueInitializer(EnumDecl enumDecl, ModuleDecl moduleDecl, string swiftRawType)
    {
        return new MethodDecl
        {
            Name = "init",
            MangledName = "$s10TestModule6StatusO8rawValueACSgSi_tcfC",
            MethodType = MethodType.Static,
            IsConstructor = true,
            CSSignature = new List<ArgumentDecl>
            {
                new()
                {
                    SwiftTypeSpec = new NamedTypeSpec($"TestModule.{enumDecl.Name}"),
                    Name = string.Empty,
                    PrivateName = string.Empty,
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = null,
                    ModuleDecl = moduleDecl
                },
                new()
                {
                    SwiftTypeSpec = new NamedTypeSpec(swiftRawType),
                    Name = "rawValue",
                    PrivateName = "rawValue",
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = null,
                    ModuleDecl = moduleDecl
                }
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = enumDecl,
            ModuleDecl = moduleDecl,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false
        };
    }

    private static PropertyDecl CreateInstanceIntProperty(string name, EnumDecl enumDecl, ModuleDecl moduleDecl)
    {
        return new PropertyDecl
        {
            Name = name,
            SwiftTypeSpec = new NamedTypeSpec("Swift.Int"),
            IsStatic = false,
            HasStorage = false,
            Accessors = new List<AccessorDecl>
            {
                new GetAccessorDecl
                {
                    Method = new MethodDecl
                    {
                        Name = $"{name}_Get",
                        MangledName = $"$s10TestModule{enumDecl.Name.Length}{enumDecl.Name}O{name}Sivg",
                        MethodType = MethodType.Instance,
                        IsConstructor = false,
                        CSSignature = new List<ArgumentDecl>
                        {
                            new()
                            {
                                SwiftTypeSpec = new NamedTypeSpec("Swift.Int"),
                                Name = string.Empty,
                                PrivateName = string.Empty,
                                IsInOut = false,
                                IsGeneric = false,
                                ParentDecl = null,
                                ModuleDecl = moduleDecl
                            }
                        },
                        GenericParameters = new List<GenericArgumentDecl>(),
                        ParentDecl = enumDecl,
                        ModuleDecl = moduleDecl,
                        Throws = false,
                        IsAsync = false,
                        IsSynthesizedAccessor = false
                    }
                }
            },
            ParentDecl = enumDecl,
            ModuleDecl = moduleDecl
        };
    }

    private static MethodDecl CreateStaticMethod(string name, EnumDecl enumDecl, ModuleDecl moduleDecl)
    {
        return new MethodDecl
        {
            Name = name,
            MangledName = $"$s10TestModule{enumDecl.Name.Length}{enumDecl.Name}O{name}yACyFZ",
            MethodType = MethodType.Static,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                new()
                {
                    SwiftTypeSpec = new NamedTypeSpec($"TestModule.{enumDecl.Name}"),
                    Name = string.Empty,
                    PrivateName = string.Empty,
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = null,
                    ModuleDecl = moduleDecl
                }
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = enumDecl,
            ModuleDecl = moduleDecl,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false
        };
    }

    private static MethodDecl CreateVoidStaticMethod(string name, EnumDecl enumDecl, ModuleDecl moduleDecl)
    {
        return new MethodDecl
        {
            Name = name,
            MangledName = $"$s10TestModule{enumDecl.Name.Length}{enumDecl.Name}O{name.Length}{name}yyFZ",
            MethodType = MethodType.Static,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                new()
                {
                    SwiftTypeSpec = new NamedTypeSpec("Swift.Void"),
                    Name = string.Empty,
                    PrivateName = string.Empty,
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = null,
                    ModuleDecl = moduleDecl
                }
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = enumDecl,
            ModuleDecl = moduleDecl,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false
        };
    }

    private static PropertyDecl CreateStaticIntProperty(string name, EnumDecl enumDecl, ModuleDecl moduleDecl)
    {
        return new PropertyDecl
        {
            Name = name,
            SwiftTypeSpec = new NamedTypeSpec("Swift.Int"),
            IsStatic = true,
            HasStorage = false,
            Accessors = new List<AccessorDecl>
            {
                new GetAccessorDecl
                {
                    Method = new MethodDecl
                    {
                        Name = $"{name}_Get",
                        MangledName = $"$s10TestModule12PlaybackModeO{name}Sivg",
                        MethodType = MethodType.Static,
                        IsConstructor = false,
                        CSSignature = new List<ArgumentDecl>
                        {
                            new()
                            {
                                SwiftTypeSpec = new NamedTypeSpec("Swift.Int"),
                                Name = string.Empty,
                                PrivateName = string.Empty,
                                IsInOut = false,
                                IsGeneric = false,
                                ParentDecl = null,
                                ModuleDecl = moduleDecl
                            }
                        },
                        GenericParameters = new List<GenericArgumentDecl>(),
                        ParentDecl = enumDecl,
                        ModuleDecl = moduleDecl,
                        Throws = false,
                        IsAsync = false,
                        IsSynthesizedAccessor = false
                    }
                }
            },
            ParentDecl = enumDecl,
            ModuleDecl = moduleDecl
        };
    }

    [Fact]
    public void Emit_NonFrozenRawStringEnum_CopiesNativeValuesAndCachesTheManagedCases()
    {
        // Regression test: non-frozen enums with String raw values must NOT use storeBytes
        // because Optional<Enum> with String raw values is not BitwiseCopyable in Swift 6+.
        // The wrapper must use withUnsafePointer + copyMemory instead.
        var typeDatabase = CreateXCFrameworkTypeDatabaseWithString();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("StatusCode", moduleDecl, isFrozen: false);
        enumDecl.RawValueTypeName = "String";
        enumDecl.Cases.Add(CreateCase("active"));
        enumDecl.Cases.Add(CreateCase("inactive"));
        enumDecl.Methods.Add(CreateStringRawValueInitializer(enumDecl, moduleDecl));

        // Context-based tracking: tests use default context (no parallelism)
        var (csOutput, swiftOutput) = EmitEnum(enumDecl, typeDatabase);

        // Should use withUnsafePointer + copyMemory pattern
        Assert.Contains("Swift.withUnsafePointer(to: result)", swiftOutput);
        Assert.Contains("copyMemory(from: Swift.UnsafeRawPointer(_srcPtr)", swiftOutput);

        // Should NOT use storeBytes API call (BitwiseCopyable crash in Swift 6+)
        Assert.DoesNotContain(".storeBytes(of:", swiftOutput);

        // Should emit Lazy<T> backing field for each case
        Assert.Contains("private static readonly Lazy<StatusCode> _lazy_active", csOutput);
        Assert.Contains("private static readonly Lazy<StatusCode> _lazy_inactive", csOutput);
        // Should set _isCachedSingleton
        Assert.Contains("_isCachedSingleton = true", csOutput);
        // Should emit arrow property
        Assert.Contains("public static StatusCode Active => _lazy_active.Value;", csOutput);
        Assert.Contains("public static StatusCode Inactive => _lazy_inactive.Value;", csOutput);
    }

    [Fact]
    public void Emit_SameNamedNestedEnumsWithStringRawValue_ProducesDistinctWrapperSymbols()
    {
        // Regression test: same-named nested enums in different containers should
        // produce distinct SBW_*_InitWithRawValue wrapper symbols to avoid collisions.
        // Use non-frozen to keep class-based emission (frozen String enums are now C# enums).
        var typeDatabase = CreateXCFrameworkTypeDatabaseWithString();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");

        // Create first nested enum: TestModule.Container1.ErrorType (non-frozen → class emission)
        var container1 = CreateStructDecl("Container1", moduleDecl);
        var enum1 = CreateNestedEnumDecl("ErrorType", container1, moduleDecl, isFrozen: false);
        enum1.RawValueTypeName = "String";
        enum1.Cases.Add(CreateCase("unknown"));
        enum1.Cases.Add(CreateCase("timeout"));
        enum1.Methods.Add(CreateStringRawValueInitializer(enum1, moduleDecl));
        container1.Types.Add(enum1);

        // Create second nested enum: TestModule.Container2.ErrorType (non-frozen → class emission)
        var container2 = CreateStructDecl("Container2", moduleDecl);
        var enum2 = CreateNestedEnumDecl("ErrorType", container2, moduleDecl, isFrozen: false);
        enum2.RawValueTypeName = "String";
        enum2.Cases.Add(CreateCase("failed"));
        enum2.Cases.Add(CreateCase("expired"));
        enum2.Methods.Add(CreateStringRawValueInitializer(enum2, moduleDecl));
        container2.Types.Add(enum2);

        // Reset shared state and emit both enums
        // Context-based tracking: tests use default context (no parallelism)
        var (_, swiftOutput1) = EmitEnum(enum1, typeDatabase);
        var (_, swiftOutput2) = EmitEnum(enum2, typeDatabase);

        // Verify distinct wrapper symbols
        Assert.Contains("SBW_TestModule_Container1_ErrorType_InitWithRawValue", swiftOutput1);
        Assert.Contains("SBW_TestModule_Container2_ErrorType_InitWithRawValue", swiftOutput2);

        // Verify they are different
        Assert.DoesNotContain("SBW_TestModule_Container2_ErrorType_InitWithRawValue", swiftOutput1);
        Assert.DoesNotContain("SBW_TestModule_Container1_ErrorType_InitWithRawValue", swiftOutput2);
    }

    [Fact]
    public void Emit_FrozenStringEnum_EmitsCSharpEnumNotClass()
    {
        // Frozen String-raw-value enums with only constructors are now emitted as C# enums
        var typeDatabase = CreateTypeDatabaseWithString();
        typeDatabase.AsyncLibraryName = "DocScanSwiftBindings";
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("ErrorCode", moduleDecl, isFrozen: true);
        enumDecl.RawValueTypeName = "String";
        enumDecl.Cases.Add(CreateCase("unknown"));
        enumDecl.Methods.Add(CreateStringRawValueInitializer(enumDecl, moduleDecl));

        // Context-based tracking: tests use default context (no parallelism)
        var (csOutput, _) = EmitEnum(enumDecl, typeDatabase);

        // Should be a C# enum whose only wrapper P/Invokes are its raw-value helpers
        Assert.Contains("public enum ErrorCode", csOutput);
        Assert.Contains("ToRawValue", csOutput);
        var imports = Regex.Matches(csOutput, "EntryPoint = \"([^\"]+)\"").Select(m => m.Groups[1].Value).ToList();
        Assert.Equal(new[] { "SBW_TestModule_ErrorCode_ToRawValue", "SBW_TestModule_ErrorCode_FromRawValue" }, imports);
    }

    [Fact]
    public void Emit_NonFrozenStringEnum_DllImportUsesAsyncLibraryName()
    {
        var typeDatabase = CreateTypeDatabaseWithString();
        typeDatabase.AsyncLibraryName = "DocScanSwiftBindings";
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("ErrorCode", moduleDecl, isFrozen: false);
        enumDecl.RawValueTypeName = "String";
        enumDecl.Cases.Add(CreateCase("unknown"));
        enumDecl.Cases.Add(CreateCase("timeout"));
        enumDecl.Methods.Add(CreateStringRawValueInitializer(enumDecl, moduleDecl));

        // Context-based tracking: tests use default context (no parallelism)
        var (csOutput, _) = EmitEnum(enumDecl, typeDatabase);

        // The wrapper P/Invoke (InitWithRawValue) should use AsyncLibraryName
        Assert.Contains("LibraryImport(\"DocScanSwiftBindings\", EntryPoint = \"SBW_TestModule_ErrorCode_InitWithRawValue\"", csOutput);
        Assert.DoesNotContain("LibraryImport(\"SwiftBindings\"", csOutput);
    }

    [Fact]
    public void Emit_FrozenStringEnum_WithRawValueConversions()
    {
        // Frozen String-raw-value enums emit as C# enums with raw value conversion extensions
        var typeDatabase = CreateTypeDatabaseWithString();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("ErrorCode", moduleDecl, isFrozen: true);
        enumDecl.RawValueTypeName = "String";
        enumDecl.Cases.Add(CreateCase("unknown"));
        enumDecl.Cases.Add(CreateCase("timeout"));
        enumDecl.Methods.Add(CreateStringRawValueInitializer(enumDecl, moduleDecl));

        // Context-based tracking: tests use default context (no parallelism)
        var (csOutput, _) = EmitEnum(enumDecl, typeDatabase);

        // Should emit C# enum with conversion extensions
        Assert.Contains("public enum ErrorCode", csOutput);
        Assert.Contains("Unknown = 0,", csOutput);
        Assert.Contains("Timeout = 1,", csOutput);
        Assert.Contains("ErrorCodeExtensions", csOutput);
        Assert.Contains("public static unsafe string ToRawValue(this ErrorCode value)", csOutput);
        Assert.Contains("public static unsafe ErrorCode? FromRawValue(string rawValue)", csOutput);
    }

    /// <summary>
    /// String registered the way the shipped Swift database registers it: frozen, 16 bytes inline,
    /// and memory-managed, so a payload of it is wrapper-backed rather than a plain C# struct.
    /// </summary>
    private static TypeDatabase CreateTypeDatabaseWithManagedString()
    {
        var typeDatabase = new TypeDatabase();
        var swiftModule = new ModuleTypeDatabase("Swift", "/usr/lib/swift/libswiftCore.dylib");
        swiftModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("Swift.Int"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.NIntType,
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Swift.Int"),
                MetadataAccessor = "$sSiMa",
                Flags = TypeRecordFlags.Frozen,
                Kind = TypeRecordKind.Struct
            });
        swiftModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("Swift.String"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("Swift", "SwiftString"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Swift.String"),
                MetadataAccessor = "$sSSMa",
                Flags = TypeRecordFlags.Frozen | TypeRecordFlags.RequiresMemoryManagement,
                Kind = TypeRecordKind.Struct,
                InlineSize = 16
            });
        typeDatabase.AddModuleDatabase(swiftModule);
        typeDatabase.AddModuleDatabase(new ModuleTypeDatabase("TestModule", "/tmp/TestModule.dylib"));
        return typeDatabase;
    }

    /// <summary>
    /// <see cref="CreateTypeDatabaseWithString"/> with a companion wrapper library, which a text raw
    /// value's conversions need.
    /// </summary>
    private static TypeDatabase CreateXCFrameworkTypeDatabaseWithString()
    {
        var typeDatabase = CreateTypeDatabaseWithString();
        typeDatabase.AsyncLibraryName = "TestModuleSwiftBindings";
        return typeDatabase;
    }

    private static TypeDatabase CreateTypeDatabaseWithString()
    {
        var typeDatabase = new TypeDatabase();
        var swiftModule = new ModuleTypeDatabase("Swift", "/usr/lib/swift/libswiftCore.dylib");
        swiftModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("Swift.Int"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.NIntType,
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Swift.Int"),
                MetadataAccessor = "$sSiMa",
                Flags = TypeRecordFlags.Frozen,
                Kind = TypeRecordKind.Struct
            });
        swiftModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("Swift.Bool"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("System", "Boolean"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Swift.Bool"),
                MetadataAccessor = "$sSbMa",
                Flags = TypeRecordFlags.Frozen,
                Kind = TypeRecordKind.Struct
            });
        swiftModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("Swift.String"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("Swift", "SwiftString"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Swift.String"),
                MetadataAccessor = "$sSSMa",
                Flags = TypeRecordFlags.Frozen,
                Kind = TypeRecordKind.Struct
            });
        typeDatabase.AddModuleDatabase(swiftModule);
        typeDatabase.AddModuleDatabase(new ModuleTypeDatabase("TestModule", "/tmp/TestModule.dylib"));
        return typeDatabase;
    }

    private static StructDecl CreateStructDecl(string name, ModuleDecl moduleDecl)
    {
        return new StructDecl
        {
            Name = name,
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"{moduleDecl.Name}.{name}"),
            MangledName = $"$s10{moduleDecl.Name}{name.Length}{name}VN",
            Properties = new List<PropertyDecl>(),
            Methods = new List<MethodDecl>(),
            Types = new List<TypeDecl>(),
            Operators = new List<OperatorDecl>(),
            Subscripts = new List<SubscriptDecl>(),
            GenericParameters = new List<GenericArgumentDecl>(),
            Conformances = new List<TypeConformance>(),
            ParentDecl = moduleDecl,
            ModuleDecl = moduleDecl,
            IsFrozen = true,
            MetadataAccessor = $"$s10{moduleDecl.Name}{name.Length}{name}VMa"
        };
    }

    private static EnumDecl CreateNestedEnumDecl(string name, StructDecl container, ModuleDecl moduleDecl, bool isFrozen)
    {
        return new EnumDecl
        {
            Name = name,
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"{moduleDecl.Name}.{container.Name}.{name}"),
            MangledName = $"$s10{moduleDecl.Name}{container.Name.Length}{container.Name}{name.Length}{name}ON",
            Cases = new List<EnumCaseDecl>(),
            Properties = new List<PropertyDecl>(),
            Methods = new List<MethodDecl>(),
            Types = new List<TypeDecl>(),
            Operators = new List<OperatorDecl>(),
            Subscripts = new List<SubscriptDecl>(),
            GenericParameters = new List<GenericArgumentDecl>(),
            Conformances = new List<TypeConformance>(),
            ParentDecl = container,
            ModuleDecl = moduleDecl,
            IsFrozen = isFrozen,
            MetadataAccessor = $"$s10{moduleDecl.Name}{container.Name.Length}{container.Name}{name.Length}{name}OMa"
        };
    }

    private static MethodDecl CreateStringRawValueInitializer(EnumDecl enumDecl, ModuleDecl moduleDecl)
    {
        return new MethodDecl
        {
            Name = "init",
            MangledName = $"$s{enumDecl.MangledName}8rawValueACSgSS_tcfC",
            MethodType = MethodType.Static,
            IsConstructor = true,
            CSSignature = new List<ArgumentDecl>
            {
                new()
                {
                    SwiftTypeSpec = new NamedTypeSpec(enumDecl.SwiftTypeName.ModuleQualifiedName),
                    Name = string.Empty,
                    PrivateName = string.Empty,
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = null,
                    ModuleDecl = moduleDecl
                },
                new()
                {
                    SwiftTypeSpec = new NamedTypeSpec("Swift.String"),
                    Name = "rawValue",
                    PrivateName = "rawValue",
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = null,
                    ModuleDecl = moduleDecl
                }
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = enumDecl,
            ModuleDecl = moduleDecl,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false
        };
    }

    [Fact]
    public void Emit_StringRawValueEnum_ConvertsToAndFromRawValue()
    {
        var typeDatabase = CreateTypeDatabaseWithString();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Level", moduleDecl, isFrozen: true);
        enumDecl.RawValueTypeName = "String";
        enumDecl.Cases.Add(CreateCase("low"));
        enumDecl.Cases.Add(CreateCase("high"));
        enumDecl.Methods.Add(CreateStringRawValueInitializer(enumDecl, moduleDecl));

        // Context-based tracking: tests use default context (no parallelism)
        var (csOutput, _) = EmitEnum(enumDecl, typeDatabase);

        // Must emit ToRawValue extension method, reading the raw value from Swift
        Assert.Contains("public static unsafe string ToRawValue(this Level value)", csOutput);
        Assert.Contains("PInvoke_ToRawValue(", csOutput);

        // Must emit FromRawValue extension method
        Assert.Contains("public static unsafe Level? FromRawValue(string rawValue)", csOutput);
    }

    [Fact]
    public void Emit_StringRawValueEnumWithInstanceMethods_EmitsCSharpEnumWithExtensions()
    {
        // Step 3a: frozen String-raw-value enums with instance methods should be C# enums
        // Instance methods are emitted as extension methods on the C# enum.
        var typeDatabase = CreateTypeDatabaseWithString();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("LogLevel", moduleDecl, isFrozen: true);
        enumDecl.RawValueTypeName = "String";
        enumDecl.Cases.Add(CreateCase("debug"));
        enumDecl.Cases.Add(CreateCase("info"));
        enumDecl.Methods.Add(CreateStringRawValueInitializer(enumDecl, moduleDecl));

        // Add an instance method (should NOT prevent simple enum emission)
        var describeMethod = new MethodDecl
        {
            Name = "describe",
            MangledName = "$s10TestModule8LogLevelO8describeSSyF",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                new()
                {
                    SwiftTypeSpec = new NamedTypeSpec("Swift.String"),
                    Name = string.Empty,
                    PrivateName = string.Empty,
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = null,
                    ModuleDecl = moduleDecl
                }
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = enumDecl,
            ModuleDecl = moduleDecl,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false
        };
        enumDecl.Methods.Add(describeMethod);

        // Context-based tracking: tests use default context (no parallelism)
        var (csOutput, swiftOutput) = EmitEnum(enumDecl, typeDatabase);

        // Should emit C# enum (not class)
        Assert.Contains("public enum LogLevel", csOutput);
        Assert.DoesNotContain("public partial class LogLevel", csOutput);
        // Should emit ToRawValue/FromRawValue extensions
        Assert.Contains("ToRawValue", csOutput);
        Assert.Contains("FromRawValue", csOutput);
        // Should emit instance method as extension method
        Assert.Contains("public static partial class LogLevelExtensions", csOutput);
        // Swift wrapper should be emitted for the instance method
        Assert.Contains("_sbw_LogLevel_describe", swiftOutput);
    }

    [Fact]
    public void Emit_StringRawValueEnumWithStaticMethods_EmitsSimpleEnum()
    {
        // BX2: frozen String-raw-value enums with static methods → simple enum + extensions
        var typeDatabase = CreateTypeDatabaseWithString();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("LogLevel", moduleDecl, isFrozen: true);
        enumDecl.RawValueTypeName = "String";
        enumDecl.Cases.Add(CreateCase("debug"));
        enumDecl.Cases.Add(CreateCase("info"));
        enumDecl.Methods.Add(CreateStringRawValueInitializer(enumDecl, moduleDecl));

        // Add a static method (BX2: no longer blocks simple enum emission)
        var factoryMethod = new MethodDecl
        {
            Name = "defaultLevel",
            MangledName = "$s10TestModule8LogLevelO07defaultD0ACyFZ",
            MethodType = MethodType.Static,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                new()
                {
                    SwiftTypeSpec = new NamedTypeSpec("TestModule.LogLevel"),
                    Name = string.Empty,
                    PrivateName = string.Empty,
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = null,
                    ModuleDecl = moduleDecl
                }
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = enumDecl,
            ModuleDecl = moduleDecl,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false
        };
        enumDecl.Methods.Add(factoryMethod);

        var (csOutput, _) = EmitEnum(enumDecl, typeDatabase);

        // BX2: emits as C# enum with static method in extensions
        Assert.Contains("public enum LogLevel", csOutput);
        Assert.Contains("DefaultLevel()", csOutput);
    }

    [Fact]
    public void Emit_StringRawValueEnumWithProperties_EmitsSimpleEnumWithExtension()
    {
        // BX2: frozen String-raw-value enums with properties → simple enum + extension getters
        var typeDatabase = CreateTypeDatabaseWithString();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("LogLevel", moduleDecl, isFrozen: true);
        enumDecl.RawValueTypeName = "String";
        enumDecl.Cases.Add(CreateCase("debug"));
        enumDecl.Cases.Add(CreateCase("info"));
        enumDecl.Methods.Add(CreateStringRawValueInitializer(enumDecl, moduleDecl));

        // Add a property (BX2: no longer blocks simple enum emission)
        enumDecl.Properties.Add(new PropertyDecl
        {
            Name = "priority",
            SwiftTypeSpec = new NamedTypeSpec("Swift.Int"),
            IsStatic = false,
            HasStorage = false,
            Accessors = new List<AccessorDecl>
            {
                new GetAccessorDecl
                {
                    Method = new MethodDecl
                    {
                        Name = "priority_Get",
                        MangledName = "$s10TestModule8LogLevelO8prioritySivg",
                        MethodType = MethodType.Instance,
                        IsConstructor = false,
                        CSSignature = new List<ArgumentDecl>
                        {
                            new()
                            {
                                SwiftTypeSpec = new NamedTypeSpec("Swift.Int"),
                                Name = string.Empty,
                                PrivateName = string.Empty,
                                IsInOut = false,
                                IsGeneric = false,
                                ParentDecl = null,
                                ModuleDecl = moduleDecl
                            }
                        },
                        GenericParameters = new List<GenericArgumentDecl>(),
                        ParentDecl = enumDecl,
                        ModuleDecl = moduleDecl,
                        Throws = false,
                        IsAsync = false,
                        IsSynthesizedAccessor = false
                    }
                }
            },
            ParentDecl = enumDecl,
            ModuleDecl = moduleDecl
        });

        // Context-based tracking: tests use default context (no parallelism)
        var (csOutput, _) = EmitEnum(enumDecl, typeDatabase);

        // BX2: Should be simple enum with extension getter for property
        Assert.Contains("public enum LogLevel", csOutput);
        Assert.Contains("LogLevelExtensions", csOutput);
        Assert.Contains("GetPriority", csOutput);
        Assert.Contains("ToRawValue", csOutput);
        Assert.DoesNotContain(": ISwiftObject", csOutput);
    }

    [Fact]
    public void Emit_StringRawValueEnumWithComplexInstanceMethod_EmitsSimpleEnumSkipsMethod()
    {
        // BX2: frozen String-raw-value enums with instance methods that have unsupported
        // parameter types → emit as simple enum, skip the incompatible method
        var typeDatabase = CreateTypeDatabaseWithString();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("LogLevel", moduleDecl, isFrozen: true);
        enumDecl.RawValueTypeName = "String";
        enumDecl.Cases.Add(CreateCase("debug"));
        enumDecl.Cases.Add(CreateCase("info"));
        enumDecl.Methods.Add(CreateStringRawValueInitializer(enumDecl, moduleDecl));

        // Add a genuinely complex instance method (non-synthesized, unsupported param type)
        var describeMethod = new MethodDecl
        {
            Name = "describe",
            MangledName = "$s10TestModule8LogLevelO8describeyAA7OptionsVF",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                new()
                {
                    SwiftTypeSpec = new TupleTypeSpec(new List<TypeSpec>()),
                    Name = string.Empty,
                    PrivateName = string.Empty,
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = null,
                    ModuleDecl = moduleDecl
                },
                new()
                {
                    SwiftTypeSpec = new NamedTypeSpec("TestModule.Options"),
                    Name = "options",
                    PrivateName = "options",
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = null,
                    ModuleDecl = moduleDecl
                }
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = enumDecl,
            ModuleDecl = moduleDecl,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false
        };
        enumDecl.Methods.Add(describeMethod);

        // Context-based tracking: tests use default context (no parallelism)
        var (csOutput, _) = EmitEnum(enumDecl, typeDatabase);

        // BX2: Simple enum emitted, incompatible method skipped
        Assert.Contains("public enum LogLevel", csOutput);
        Assert.Contains("ToRawValue", csOutput);
        Assert.DoesNotContain("Describe", csOutput);  // complex method skipped
        Assert.DoesNotContain(": ISwiftObject", csOutput);
    }

    [Fact]
    public void Emit_StringRawValueEnumWithComplexReturnType_EmitsSimpleEnumSkipsMethod()
    {
        // BX2: instance method with unsupported return type → simple enum, method skipped
        var typeDatabase = CreateTypeDatabaseWithString();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("LogLevel", moduleDecl, isFrozen: true);
        enumDecl.RawValueTypeName = "String";
        enumDecl.Cases.Add(CreateCase("debug"));
        enumDecl.Cases.Add(CreateCase("info"));
        enumDecl.Methods.Add(CreateStringRawValueInitializer(enumDecl, moduleDecl));

        // Add an instance method returning a complex type (Array — not primitive/string/bool/void/self)
        var toArrayMethod = new MethodDecl
        {
            Name = "components",
            MangledName = "$s10TestModule8LogLevelO10componentsSaySSGyF",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                new()
                {
                    SwiftTypeSpec = new NamedTypeSpec("Swift.Array"),
                    Name = string.Empty,
                    PrivateName = string.Empty,
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = null,
                    ModuleDecl = moduleDecl
                }
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = enumDecl,
            ModuleDecl = moduleDecl,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false
        };
        enumDecl.Methods.Add(toArrayMethod);

        // Context-based tracking: tests use default context (no parallelism)
        var (csOutput, _) = EmitEnum(enumDecl, typeDatabase);

        // BX2: Simple enum emitted, incompatible method skipped
        Assert.Contains("public enum LogLevel", csOutput);
        Assert.Contains("ToRawValue", csOutput);
        Assert.DoesNotContain("Components", csOutput);  // complex return skipped
        Assert.DoesNotContain(": ISwiftObject", csOutput);
    }

    private static TypeDatabase CreateTypeDatabaseWithNonFrozenStruct()
    {
        var typeDatabase = new TypeDatabase();
        var swiftModule = new ModuleTypeDatabase("Swift", "/usr/lib/swift/libswiftCore.dylib");
        swiftModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("Swift.Int"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.NIntType,
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Swift.Int"),
                MetadataAccessor = "$sSiMa",
                Flags = TypeRecordFlags.Frozen,
                Kind = TypeRecordKind.Struct
            });
        swiftModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("Swift.Bool"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("System", "Boolean"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Swift.Bool"),
                MetadataAccessor = "$sSbMa",
                Flags = TypeRecordFlags.Frozen,
                Kind = TypeRecordKind.Struct
            });
        typeDatabase.AddModuleDatabase(swiftModule);

        var imagePipelineModule = new ModuleTypeDatabase("ImagePipeline", "/tmp/ImagePipeline.dylib");
        imagePipelineModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("ImagePipeline.ImageResponse"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("ImagePipeline", "ImageResponse"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("ImagePipeline.ImageResponse"),
                MetadataAccessor = "$s13ImagePipeline13ImageResponseVMa",
                Flags = TypeRecordFlags.None, // NOT frozen — ClassWithOpaquePayload
                Kind = TypeRecordKind.Struct
            });
        typeDatabase.AddModuleDatabase(imagePipelineModule);
        return typeDatabase;
    }

    private static TypeDatabase CreateTypeDatabaseWithCrossModuleClass()
    {
        // Two modules: `Lib` (where the enum is declared) and `Dep` (which owns the class payload).
        // An enum in one module carries a payload type owned by another.
        var typeDatabase = CreateTypeDatabase();
        var depModule = new ModuleTypeDatabase("Dep", "/tmp/Dep.dylib");
        depModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("Dep.ForeignClass"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("Dep", "ForeignClass"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Dep.ForeignClass"),
                MetadataAccessor = "$s3Dep12ForeignClassCMa",
                Flags = TypeRecordFlags.RequiresMemoryManagement,
                Kind = TypeRecordKind.Class
            });
        typeDatabase.AddModuleDatabase(depModule);
        typeDatabase.AddModuleDatabase(new ModuleTypeDatabase("Lib", "/tmp/Lib.dylib"));
        return typeDatabase;
    }

    private static TypeDatabase CreateTypeDatabaseWithCrossModuleFrozenStruct()
    {
        var typeDatabase = CreateTypeDatabase();
        var depModule = new ModuleTypeDatabase("Dep", "/tmp/Dep.dylib");
        depModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("Dep.ForeignPoint"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("Dep", "ForeignPoint"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Dep.ForeignPoint"),
                MetadataAccessor = "$s3Dep12ForeignPointVMa",
                Flags = TypeRecordFlags.Frozen,
                Kind = TypeRecordKind.Struct
            });
        typeDatabase.AddModuleDatabase(depModule);
        typeDatabase.AddModuleDatabase(new ModuleTypeDatabase("Lib", "/tmp/Lib.dylib"));
        return typeDatabase;
    }

    private static TypeDatabase CreateTypeDatabaseWithCrossModuleNonFrozenStruct()
    {
        var typeDatabase = CreateTypeDatabase();
        var depModule = new ModuleTypeDatabase("Dep", "/tmp/Dep.dylib");
        depModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("Dep.ForeignConfig"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("Dep", "ForeignConfig"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Dep.ForeignConfig"),
                MetadataAccessor = "$s3Dep13ForeignConfigVMa",
                Flags = TypeRecordFlags.None, // NOT frozen — ClassWithOpaquePayload shape
                Kind = TypeRecordKind.Struct
            });
        typeDatabase.AddModuleDatabase(depModule);
        typeDatabase.AddModuleDatabase(new ModuleTypeDatabase("Lib", "/tmp/Lib.dylib"));
        return typeDatabase;
    }

    private static TypeDatabase CreateTypeDatabaseWithProtocol(string protocolModule, string protocolName)
    {
        var typeDatabase = new TypeDatabase();
        var swiftModule = new ModuleTypeDatabase("Swift", "/usr/lib/swift/libswiftCore.dylib");
        swiftModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("Swift.Int"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.NIntType,
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Swift.Int"),
                MetadataAccessor = "$sSiMa",
                Flags = TypeRecordFlags.Frozen,
                Kind = TypeRecordKind.Struct
            });
        swiftModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("Swift.Bool"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("System", "Boolean"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Swift.Bool"),
                MetadataAccessor = "$sSbMa",
                Flags = TypeRecordFlags.Frozen,
                Kind = TypeRecordKind.Struct
            });
        typeDatabase.AddModuleDatabase(swiftModule);

        // Create the test module with the protocol registration
        var testModuleDb = new ModuleTypeDatabase(protocolModule, $"/tmp/{protocolModule}.dylib");
        testModuleDb.RegisterType(
            SwiftTypeName.FromModuleQualifiedName($"{protocolModule}.{protocolName}"),
            new TypeRecord
            {
                // The generated C# namespace uses the Swift module name directly.
                // The cross-module qualification gate compares the protocol's emission
                // namespace against the consuming enum's raw module name, so a spurious prefix
                // makes a same-module reference read as cross-module.
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName(protocolModule, $"I{protocolName}"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"{protocolModule}.{protocolName}"),
                MetadataAccessor = $"$s{protocolModule}{protocolName}Ma",
                Flags = TypeRecordFlags.None,
                Kind = TypeRecordKind.Protocol
            });
        typeDatabase.AddModuleDatabase(testModuleDb);

        return typeDatabase;
    }

    // Mirror of CreateTypeDatabaseWithProtocol but the protocol carries a Self/associated-type
    // requirement, so its TypeRecord is Kind=Protocol (AllProtocolsHaveTypeRecords stays true) yet
    // ProtocolProxyEmitter never writes a `{P}Proxy` class for it (EmitProxyClass early-returns on
    // HasSelfRequirement/HasAssociatedTypes). This is the `any Encodable` shape: a stdlib existential
    // the consuming module never declares — so it is also absent from the suppressed-proxy name set.
    // The flag is parameterized because the real stdlib `Encodable` TypeRecord carries
    // HasAssociatedTypes, while other Self-requirement stdlib protocols carry HasSelfRequirement; the
    // degrade predicate is `HasSelfRequirement || HasAssociatedTypes`, so both arms must be pinned.
    private static TypeDatabase CreateTypeDatabaseWithSelfRequirementProtocol(
        string protocolModule, string protocolName, TypeRecordFlags selfOrAssociatedFlag)
    {
        var typeDatabase = new TypeDatabase();
        var swiftModule = new ModuleTypeDatabase("Swift", "/usr/lib/swift/libswiftCore.dylib");
        swiftModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("Swift.Int"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.NIntType,
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Swift.Int"),
                MetadataAccessor = "$sSiMa",
                Flags = TypeRecordFlags.Frozen,
                Kind = TypeRecordKind.Struct
            });
        typeDatabase.AddModuleDatabase(swiftModule);

        var testModuleDb = new ModuleTypeDatabase(protocolModule, $"/tmp/{protocolModule}.dylib");
        testModuleDb.RegisterType(
            SwiftTypeName.FromModuleQualifiedName($"{protocolModule}.{protocolName}"),
            new TypeRecord
            {
                // The generated C# namespace uses the Swift module name directly.
                // The cross-module qualification gate compares the protocol's emission
                // namespace against the consuming enum's raw module name, so a spurious prefix
                // makes a same-module reference read as cross-module.
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName(protocolModule, $"I{protocolName}"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"{protocolModule}.{protocolName}"),
                MetadataAccessor = $"$s{protocolModule}{protocolName}Ma",
                Flags = selfOrAssociatedFlag,
                Kind = TypeRecordKind.Protocol
            });
        typeDatabase.AddModuleDatabase(testModuleDb);

        return typeDatabase;
    }

    [Theory]
    // Real stdlib `Encodable` carries HasAssociatedTypes; other Self-requirement stdlib protocols
    // carry HasSelfRequirement. The degrade predicate ORs the two, so pin both arms end-to-end.
    [InlineData(TypeRecordFlags.HasSelfRequirement)]
    [InlineData(TypeRecordFlags.HasAssociatedTypes)]
    public void Emit_TryGetWithSelfRequirementExistential_DegradesInsteadOfDanglingProxy(
        TypeRecordFlags selfOrAssociatedFlag)
    {
        // The `Task.requestJSONEncodable(any Encodable)` shape. `Encodable` carries an
        // associated-type/Self requirement, so ProtocolProxyEmitter.EmitProxyClass emits NO
        // `EncodableProxy` class and GetPublicExistentialType degrades the TryGet out-parameter to
        // `object`. But the payload still has a Kind=Protocol TypeRecord, so AllProtocolsHaveTypeRecords
        // is true and — because the stdlib protocol is never in the module's suppressed-proxy set —
        // IsProxyReferenceSuppressed reads false. Before the reconciliation the marshalling body
        // therefore shipped a live `new EncodableProxy(` for a class that is never emitted (a dangling
        // CS0246). The body must instead degrade to the proxy-suppressed throw stub, exactly as an
        // in-module suppressed proxy does.
        var typeDatabase = CreateTypeDatabaseWithSelfRequirementProtocol(
            "TestModule", "Encodable", selfOrAssociatedFlag);
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Task", moduleDecl, isFrozen: true);

        var jsonCase = CreateCase("requestJSONEncodable");
        jsonCase.AssociatedValues.Add(new ProtocolListTypeSpec(new[] { new NamedTypeSpec("TestModule.Encodable") }));
        enumDecl.Cases.Add(jsonCase);
        enumDecl.Cases.Add(CreateCase("none"));

        var (csOutput, _) = EmitEnum(enumDecl, typeDatabase);

        // Reference-closure: the never-emitted proxy must NOT be constructed anywhere in the body.
        Assert.DoesNotContain("new EncodableProxy(", csOutput);
        // And the member must visibly degrade (compile-time poison + runtime backstop), not silently
        // drop — so a consumer reading it gets the honest "proxy could not be generated" signal.
        Assert.Contains("SB0006", csOutput);
        Assert.Contains("NotSupportedException", csOutput);
    }

    [Theory]
    // CONSUME sibling of the TryGet degrade above, for the CONSTRAINED shape: `any Encodable<Int>`
    // projects to the generic interface (`IEncodable<nint>`, not `object`), so the case-factory
    // wrap-fallback gate's `publicType != "object"` arm passes — and because the foreign Self/AT
    // protocol is never in the suppressed-NAME set, the name-half gate alone would ship a live
    // `static __v => new EncodableProxy(__v)` for a proxy class that is structurally never emitted
    // (dangling CS0246). The factory must drop the fallback (no-fallback GetOrCreate overload)
    // exactly as it does for a name-suppressed proxy; the member itself stays.
    // Outside xcframework mode the case has no @_cdecl case factory, and the direct path that
    // remains cannot hold an existential payload's owner across the call or roll back its +1, so
    // the factory is refused (the cdecl sibling below keeps it). The never-emitted proxy is still
    // referenced nowhere.
    [InlineData(TypeRecordFlags.HasSelfRequirement)]
    [InlineData(TypeRecordFlags.HasAssociatedTypes)]
    public void Emit_EnumCaseFactoryWithConstrainedSelfATExistential_DirectPath_RefusesTheFactory(
        TypeRecordFlags selfOrAssociatedFlag)
    {
        var typeDatabase = CreateTypeDatabaseWithSelfRequirementProtocol(
            "TestModule", "Encodable", selfOrAssociatedFlag);
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Task", moduleDecl, isFrozen: true);

        var jsonCase = CreateCase("requestJSONEncodable");
        jsonCase.AssociatedValues.Add(new ProtocolListTypeSpec(new[]
        {
            new NamedTypeSpec("TestModule.Encodable", new TypeSpec[] { new NamedTypeSpec("Swift.Int") })
        }));
        enumDecl.Cases.Add(jsonCase);
        enumDecl.Cases.Add(CreateCase("none"));

        var (csOutput, _) = EmitEnum(enumDecl, typeDatabase);

        // The never-emitted proxy must NOT be referenced anywhere in the body.
        Assert.DoesNotContain("new EncodableProxy(", csOutput);
        Assert.DoesNotContain("Task RequestJSONEncodable(", csOutput);
        Assert.Contains("no @_cdecl case factory", csOutput);
        Assert.DoesNotContain("ExistentialContainerFactory.GetOrCreate", csOutput);
    }

    [Theory]
    // Same residual through the @_cdecl case-factory arm (non-frozen enum in xcframework mode):
    // the cdecl marshalling block builds its own GetOrCreate wrap fallback and must drop it for a
    // structurally never-emitted (Self/AT) proxy just like its name-suppressed arm does.
    [InlineData(TypeRecordFlags.HasSelfRequirement)]
    [InlineData(TypeRecordFlags.HasAssociatedTypes)]
    public void Emit_CdeclEnumCaseFactoryWithConstrainedSelfATExistential_DropsWrapFallback(
        TypeRecordFlags selfOrAssociatedFlag)
    {
        var typeDatabase = CreateTypeDatabaseWithSelfRequirementProtocol(
            "TestModule", "Encodable", selfOrAssociatedFlag);
        typeDatabase.AsyncLibraryName = "TestModuleSwiftBindings";
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Task", moduleDecl, isFrozen: false);

        var jsonCase = CreateCase("requestJSONEncodable");
        jsonCase.AssociatedValues.Add(new ProtocolListTypeSpec(new[]
        {
            new NamedTypeSpec("TestModule.Encodable", new TypeSpec[] { new NamedTypeSpec("Swift.Int") })
        }));
        enumDecl.Cases.Add(jsonCase);
        enumDecl.Cases.Add(CreateCase("none"));

        var (csOutput, _) = EmitEnum(enumDecl, typeDatabase);

        Assert.DoesNotContain("new EncodableProxy(", csOutput);
        // The cdecl marshalling arm still runs — no-fallback overload with owns-bit + keep-alive threaded.
        Assert.Contains("out valueOwns, out valueKeepAlive)", csOutput);
    }

    [Fact]
    public void Emit_ExistentialWithKnownProxy_FactoryUsesInterfaceType()
    {
        // Register ImageProcessing as a known protocol
        var typeDatabase = CreateTypeDatabaseWithProtocol("TestModule", "ImageProcessing");
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        // xcframework mode: an existential payload is prepared only by the @_cdecl case factory.
        typeDatabase.AsyncLibraryName = "TestModuleSwiftBindings";
        var enumDecl = CreateEnumDecl("ImageError", moduleDecl, isFrozen: true);

        var failedCase = CreateCase("processingFailed");
        // Single-protocol existential associated value
        failedCase.AssociatedValues.Add(new ProtocolListTypeSpec(new[] { new NamedTypeSpec("TestModule.ImageProcessing") }));
        enumDecl.Cases.Add(failedCase);
        enumDecl.Cases.Add(CreateCase("none"));

        var (csOutput, _) = EmitEnum(enumDecl, typeDatabase);

        // Factory signature should use interface type
        Assert.Contains("IImageProcessing", csOutput);
        Assert.Contains("public static unsafe ImageError ProcessingFailed(IImageProcessing", csOutput);
        // Body should extract container via ExistentialContainerFactory
        Assert.Contains("ExistentialContainerFactory.GetOrCreate", csOutput);
    }

    /// <summary>
    /// A library marker that changes the existential's layout (class-bound: one reference, or
    /// beside Error alone: an opaque one-table container rather than the boxed error) has no TryGet
    /// read or case factory at the right size, so both are refused; an ordinary marker beside a
    /// protocol keeps them.
    /// </summary>
    [Theory]
    [InlineData("TestModule.ImageProcessing", "MarkerLib.ClassTag", "", false)]
    [InlineData("Swift.Error", "MarkerLib.Tag", "", false)]
    [InlineData("TestModule.ImageProcessing", "MarkerLib.Tag", "", true)]
    // Held in an optional or a collection, the container is minted all the same.
    [InlineData("Swift.Error", "MarkerLib.Tag", "Swift.Optional", false)]
    [InlineData("Swift.Error", "MarkerLib.Tag", "Swift.Array", false)]
    public void Emit_ExistentialPayloadWithLayoutChangingMarker_RefusesTheReadAndTheFactory(string protocol, string marker, string holder, bool readable)
    {
        var typeDatabase = CreateTypeDatabaseWithProtocol("TestModule", "ImageProcessing");
        var markerModule = new ModuleTypeDatabase("MarkerLib", "/tmp/MarkerLib.dylib");
        foreach (var (name, flags) in new[]
        {
            ("Tag", TypeRecordFlags.MarkerProtocol),
            ("ClassTag", TypeRecordFlags.MarkerProtocol | TypeRecordFlags.ClassBound),
        })
        {
            markerModule.RegisterType(SwiftTypeName.FromModuleQualifiedName($"MarkerLib.{name}"), new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("MarkerLib", $"I{name}"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"MarkerLib.{name}"),
                MetadataAccessor = string.Empty,
                Flags = flags,
                Kind = TypeRecordKind.Protocol,
            });
        }
        typeDatabase.AddModuleDatabase(markerModule);
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        typeDatabase.AsyncLibraryName = "TestModuleSwiftBindings";
        var enumDecl = CreateEnumDecl("TaggedError", moduleDecl, isFrozen: true);
        var failedCase = CreateCase("failed");
        TypeSpec payload = new ProtocolListTypeSpec(new[] { new NamedTypeSpec(protocol), new NamedTypeSpec(marker) });
        if (holder.Length > 0)
            payload = new NamedTypeSpec(holder, payload);
        failedCase.AssociatedValues.Add(payload);
        enumDecl.Cases.Add(failedCase);
        enumDecl.Cases.Add(CreateCase("none"));

        var (csOutput, _) = EmitEnum(enumDecl, typeDatabase);

        Assert.Equal(readable, csOutput.Contains("bool TryGetFailed("));
        // Nor does either factory build the container (the @_cdecl one would box an Error as object).
        Assert.Equal(readable, csOutput.Contains("TaggedError Failed("));
        Assert.DoesNotContain("ErrorProxy", csOutput);
    }

    [Fact]
    public void Emit_ExistentialWithoutProxy_UsesAnyError()
    {
        // Swift.Error is a well-known protocol → maps to Swift.Foundation.AnyError (not ExistentialContainer1)
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("LoadError", moduleDecl, isFrozen: true);

        var failedCase = CreateCase("failed");
        failedCase.AssociatedValues.Add(new ProtocolListTypeSpec(new[] { new NamedTypeSpec("Swift.Error") }));
        enumDecl.Cases.Add(failedCase);
        enumDecl.Cases.Add(CreateCase("none"));

        var (csOutput, _) = EmitEnum(enumDecl, typeDatabase);

        // Should use AnyError (well-known runtime type, no proxy)
        Assert.Contains("Swift.Foundation.AnyError", csOutput);
        // Should NOT contain raw ExistentialContainer or interface type
        Assert.DoesNotContain("IError", csOutput);
    }

    public static TheoryData<string, ProtocolListTypeSpec> ZeroWitnessExistentials => new()
    {
        { "any Sendable", new ProtocolListTypeSpec(new[] { new NamedTypeSpec("Swift.Sendable") }) },
        { "Any", new ProtocolListTypeSpec() },
    };

    [Theory]
    [MemberData(nameof(ZeroWitnessExistentials))]
    public void Emit_TryGetWithZeroWitnessExistential_UnboxesAndReleasesPayload(string shape, ProtocolListTypeSpec payload)
    {
        // A marker-only existential has no witness table and no proxy: it is the `Any` layout,
        // projected to `object`. The SwiftDraw `invalidAttribute(value: any Sendable)` shape used to
        // construct a `SendableProxy` no emitter writes (CS0246).
        var typeDatabase = CreateTypeDatabaseWithString();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("ParseError", moduleDecl, isFrozen: true);

        var valueCase = CreateCase("invalid");
        valueCase.AssociatedValues.Add(payload);
        enumDecl.Cases.Add(valueCase);
        enumDecl.Cases.Add(CreateCase("none"));

        var (csOutput, _) = EmitEnum(enumDecl, typeDatabase);

        Assert.DoesNotContain("SendableProxy", csOutput);
        Assert.Contains("TryGetInvalid([MaybeNullWhen(false)] out object ", csOutput);
        Assert.Contains("ExistentialContainer0.Unbox(", csOutput);
        // Unbox copies, so the enum copy's +1 on the payload is released with the Any witnesses.
        Assert.Contains("GetExistentialTypeMetadata(0)", csOutput);
        Assert.Contains("ValueWitnessTable->Destroy(", csOutput);
        _ = shape;
    }

    [Fact]
    public void Emit_LabeledTupleWithMarkerExistential_UsesZeroWitnessElementMetadata()
    {
        // `case invalidAttribute(name: String, value: any Sendable)`: the tuple metadata accessor must
        // describe the element as the zero-witness existential. Counting the marker protocol asked
        // for a one-witness container, whose layout is a word wider than the payload.
        var typeDatabase = CreateTypeDatabaseWithString();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("ParseError", moduleDecl, isFrozen: true);

        var attributeCase = CreateCase("invalidAttribute");
        attributeCase.AssociatedValues.Add(new NamedTypeSpec("Swift.String") { TypeLabel = "name" });
        attributeCase.AssociatedValues.Add(
            new ProtocolListTypeSpec(new[] { new NamedTypeSpec("Swift.Sendable") }) { TypeLabel = "value" });
        enumDecl.Cases.Add(attributeCase);
        enumDecl.Cases.Add(CreateCase("none"));

        var (csOutput, _) = EmitEnum(enumDecl, typeDatabase);

        Assert.DoesNotContain("SendableProxy", csOutput);
        Assert.Contains("GetExistentialTypeMetadata(0)", csOutput);
        Assert.DoesNotContain("GetExistentialTypeMetadata(1)", csOutput);
        Assert.Contains("out object value", csOutput);
        Assert.Contains("ExistentialContainer0.Unbox(", csOutput);
    }

    [Theory]
    [MemberData(nameof(ZeroWitnessExistentials))]
    public void Emit_CdeclEnumCaseFactoryWithZeroWitnessExistential_BoxesAndReleasesOwnedContainer(string shape, ProtocolListTypeSpec payload)
    {
        // The factory takes `object` and boxes it; Box yields an owned +1 that the borrowing
        // @_cdecl wrapper copies, so the finally must destroy it (owns-bit set) with the zero-witness
        // layout. A cast to ISwiftExistentialConvertible would throw for every boxed C# value.
        var typeDatabase = CreateTypeDatabaseWithString();
        typeDatabase.AsyncLibraryName = "TestModuleSwiftBindings";
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("ParseError", moduleDecl, isFrozen: false);

        var valueCase = CreateCase("invalid");
        valueCase.AssociatedValues.Add(payload);
        enumDecl.Cases.Add(valueCase);
        enumDecl.Cases.Add(CreateCase("none"));

        var (csOutput, _) = EmitEnum(enumDecl, typeDatabase);

        Assert.Contains("public static unsafe ParseError Invalid(object ", csOutput);
        Assert.Contains("ExistentialContainer0.Box(", csOutput);
        Assert.DoesNotContain("ISwiftExistentialConvertible", csOutput);
        Assert.Matches(@"\w+Owns = true;", csOutput);
        Assert.Matches(@"DestroyAndFreeExistential\(\w+, 0, \w+Owns\)", csOutput);
        _ = shape;
    }

    [Fact]
    public void Emit_TryGetWithExistentialProxy_WrapsInProxy()
    {
        // Register protocol so we get interface types
        var typeDatabase = CreateTypeDatabaseWithProtocol("TestModule", "ImageDecoding");
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("DecodeResult", moduleDecl, isFrozen: true);

        var decodedCase = CreateCase("decoded");
        decodedCase.AssociatedValues.Add(new ProtocolListTypeSpec(new[] { new NamedTypeSpec("TestModule.ImageDecoding") }));
        enumDecl.Cases.Add(decodedCase);
        enumDecl.Cases.Add(CreateCase("none"));

        var (csOutput, _) = EmitEnum(enumDecl, typeDatabase);

        // TryGet out parameter should use interface type
        Assert.Contains("out IImageDecoding value", csOutput);
        // Body should marshal to temp container then wrap in proxy
        Assert.Contains("_value_raw", csOutput);
        Assert.Contains("new ImageDecodingProxy(", csOutput);
    }

    [Fact]
    public void Emit_TupleTryGetWithMixedExistentials_MixesInterfaceAndAnyError()
    {
        // One known protocol, one well-known stdlib protocol in a tuple
        var typeDatabase = CreateTypeDatabaseWithProtocol("TestModule", "ImageProcessing");
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("PipelineError", moduleDecl, isFrozen: true);

        var failedCase = CreateCase("failed");
        // Tuple: (known protocol, Swift.Error)
        failedCase.AssociatedValues.Add(new TupleTypeSpec(new List<TypeSpec>
        {
            new ProtocolListTypeSpec(new[] { new NamedTypeSpec("TestModule.ImageProcessing") }),
            new ProtocolListTypeSpec(new[] { new NamedTypeSpec("Swift.Error") })
        }));
        enumDecl.Cases.Add(failedCase);
        enumDecl.Cases.Add(CreateCase("none"));

        var (csOutput, _) = EmitEnum(enumDecl, typeDatabase);

        // Known protocol → interface type in out param
        Assert.Contains("out IImageProcessing value0", csOutput);
        // Swift.Error → AnyError in out param (well-known runtime type)
        Assert.Contains("out Swift.Foundation.AnyError value1", csOutput);
        // Proxy wrapping for known protocol
        Assert.Contains("new ImageProcessingProxy(", csOutput);
    }

    /// <summary>
    /// A case constructor hands Swift the pointer its associated value's wrapper owns. Reading it
    /// is the wrapper's last use, so the wrapper is held until the constructor call has returned.
    /// </summary>
    /// <summary>
    /// An optional associated value crosses as the pointer its wrapper owns, or null. The
    /// argument is held until the case constructor call has returned, as a non-optional one is.
    /// </summary>
    [Fact]
    public void Emit_EnumCaseWithOptionalNonFrozenStructParam_HoldsTheValueUntilTheCallReturns()
    {
        var typeDatabase = CreateTypeDatabaseWithNonFrozenStruct();
        typeDatabase.AddOutOfModuleTypes(new[]
        {
            (identifier: SwiftTypeName.FromModuleQualifiedName("Swift.Optional"), record: new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("Swift", "SwiftOptional"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Swift.Optional"),
                MetadataAccessor = "$sSqMa",
                Flags = TypeRecordFlags.Frozen,
                Kind = TypeRecordKind.Enum
            })
        });
        typeDatabase.AsyncLibraryName = "/tmp/ImagePipelineWrapper.dylib";
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("ImagePipeline");
        var enumDecl = CreateEnumDecl("ImageError", moduleDecl, isFrozen: false);
        var failedCase = CreateCase("failed");
        failedCase.AssociatedValues.Add(new NamedTypeSpec("Swift.Optional", new NamedTypeSpec("ImagePipeline.ImageResponse")));
        enumDecl.Cases.Add(failedCase);
        enumDecl.Cases.Add(CreateCase("none"));

        var (csOutput, _) = EmitEnum(enumDecl, typeDatabase);

        var read = System.Text.RegularExpressions.Regex.Match(csOutput, @"(\w+) is \{ \} \w+ \? \w+\.Payload\.DangerousGetHandle\(\)");
        Assert.True(read.Success, csOutput);
        BorrowedOwnerAssert.HeldAfter(csOutput, read.Value, read.Groups[1].Value);
    }

    [Fact]
    public void Emit_NonFrozenStructPayload_PreservesTheBorrowAndDestroysTheEnumCopy()
    {
        // Non-frozen struct as enum case associated value → P/Invoke uses IntPtr + .Payload.DangerousGetHandle()
        var typeDatabase = CreateTypeDatabaseWithNonFrozenStruct();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("ImagePipeline");
        var enumDecl = CreateEnumDecl("ImageError", moduleDecl, isFrozen: false);
        var failedCase = CreateCase("failed");
        failedCase.AssociatedValues.Add(new NamedTypeSpec("ImagePipeline.ImageResponse"));
        enumDecl.Cases.Add(failedCase);
        enumDecl.Cases.Add(CreateCase("none"));

        var (csOutput, _) = EmitEnum(enumDecl, typeDatabase);

        // P/Invoke parameter should use IntPtr (not the C# class name)
        Assert.Contains("IntPtr imageResponse)", csOutput);
        // Call site should extract the SafeHandle payload
        Assert.Contains(".Payload.DangerousGetHandle()", csOutput);
        // P/Invoke declaration should use IntPtr, not ImageResponse
        Assert.Contains("PInvoke_Failed(SwiftIndirectResult", csOutput);
        Assert.DoesNotContain("PInvoke_Failed(SwiftIndirectResult result, ImagePipeline.ImageResponse", csOutput);

        // The runtime's copy of the payload, which the returned wrapper owns…
        Assert.Contains("MarshalExtractedPayloadValue<", csOutput);
        Assert.Contains(">(enumCopy, _value_meta.Size)", csOutput);
        // …and the matching release of the source the copy was taken from.
        Assert.Contains("Destroy(enumCopy, _value_meta)", csOutput);

        var read = System.Text.RegularExpressions.Regex.Match(csOutput, @"(\w+)\.Payload\.DangerousGetHandle\(\)");
        Assert.True(read.Success, csOutput);
        BorrowedOwnerAssert.HeldAfter(csOutput, read.Value, read.Groups[1].Value);
    }

    [Fact]
    public void Emit_TupleTryGetWithWrapperBackedElement_ReleasesThatElementAtItsOwnOffset()
    {
        // The copying arm is per ELEMENT, not per TryGet: a tuple payload reaches each element
        // through its own offset into the same enum copy, so a wrapper-backed element there needs
        // the same balancing release as a single payload does — taken with the ELEMENT's witness at
        // the ELEMENT's offset, because its siblings own their slots independently and may be on
        // the adopt arm (or be trivial and own nothing). Missing it leaks one retain per extraction
        // exactly as in the single-payload case, and destroying the whole enum copy instead would
        // over-release whichever sibling had already handed its +1 to a wrapper.
        var typeDatabase = CreateTypeDatabaseWithNonFrozenStruct();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("ImagePipeline");
        var enumDecl = CreateEnumDecl("ImageError", moduleDecl, isFrozen: false);
        var failedCase = CreateCase("failed");
        // (wrapper-backed struct, trivial Int): one element on the copying arm, one owning nothing.
        failedCase.AssociatedValues.Add(new TupleTypeSpec(new List<TypeSpec>
        {
            new NamedTypeSpec("ImagePipeline.ImageResponse"),
            new NamedTypeSpec("Swift.Int")
        }));
        enumDecl.Cases.Add(failedCase);
        enumDecl.Cases.Add(CreateCase("none"));

        var (csOutput, _) = EmitEnum(enumDecl, typeDatabase);

        // The runtime's copy of the element, read from the element's offset…
        Assert.Contains(">(enumCopy + (int)offset0, _value0_meta.Size)", csOutput);
        // …and the release of that same slot with that element's own witness table.
        Assert.Contains("Destroy(enumCopy + (int)offset0, _value0_meta)", csOutput);
        // The whole-copy release belongs to the single-payload shape; here it would take out the
        // trivial sibling's slot as well as the one already released above.
        Assert.DoesNotContain("Destroy(enumCopy, metadata)", csOutput);
    }

    [Fact]
    public void Emit_TryGetWithClassPayload_DoesNotReleaseTheEnumCopysReference()
    {
        // Control for the release above: a class payload takes the ADOPT arm — the enum copy's
        // +1 is handed to the wrapper (MarshalFromSwift → NewFromPayload adopts exactly one
        // reference), so releasing the buffer as well would over-release and free an object the
        // caller is still holding. The release therefore belongs to the copying arm only, not to
        // the end of TryGet.
        var typeDatabase = CreateTypeDatabaseWithCrossModuleClass();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("Lib");
        var enumDecl = CreateEnumDecl("CrossModResult", moduleDecl, isFrozen: false);
        var completedCase = CreateCase("completed");
        completedCase.AssociatedValues.Add(new NamedTypeSpec("Dep.ForeignClass") { TypeLabel = "payload" });
        enumDecl.Cases.Add(completedCase);
        enumDecl.Cases.Add(CreateCase("none"));

        var (csOutput, _) = EmitEnum(enumDecl, typeDatabase);

        // The adopt arm reads the class pointer out of the buffer and hands it over as-is.
        Assert.Contains("_value_classPtr = *(IntPtr*)(enumCopy)", csOutput);
        Assert.DoesNotContain("ValueWitnessTable->Destroy(enumCopy", csOutput);
    }

    [Fact]
    public void Emit_EnumCaseWithCrossModuleClassPayload_EmitsFactoryAndExtractor()
    {
        // Regression: an enum in module `Lib` with `.completed(payload: Dep.ForeignClass)`
        // must emit BOTH the `Completed` factory AND the `TryGetCompleted` extractor when the
        // payload type lives in a *different* module. The bug had the factory + extractor silently
        // dropped while the sibling `failed(error: any Swift.Error)` case still emitted — this
        // test locks the cross-module class-payload code path so the TypeDatabase lookup,
        // projection, and guard wiring stay symmetric.
        var typeDatabase = CreateTypeDatabaseWithCrossModuleClass();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("Lib");
        var enumDecl = CreateEnumDecl("CrossModResult", moduleDecl, isFrozen: false);

        var completedCase = CreateCase("completed");
        completedCase.AssociatedValues.Add(new NamedTypeSpec("Dep.ForeignClass") { TypeLabel = "payload" });
        enumDecl.Cases.Add(completedCase);

        var failedCase = CreateCase("failed");
        failedCase.AssociatedValues.Add(new ProtocolListTypeSpec(new[] { new NamedTypeSpec("Swift.Error") }) { TypeLabel = "error" });
        enumDecl.Cases.Add(failedCase);

        enumDecl.Cases.Add(CreateCase("canceled"));

        var (csOutput, _) = EmitEnum(enumDecl, typeDatabase);

        // Factory: signature must use the cross-module class type
        Assert.Contains("public static unsafe CrossModResult Completed(Dep.ForeignClass payload)", csOutput);
        // Extractor: signature must use the cross-module class type
        Assert.Contains("public bool TryGetCompleted([MaybeNullWhen(false)] out Dep.ForeignClass value)", csOutput);
        // Class-payload extraction ADOPTS the +1 the enum-level InitializeWithCopy already
        // deposited on the never-destroyed enum-copy buffer: the class pointer is read and
        // handed straight to MarshalFromSwift, whose NewFromPayload consumes exactly one
        // reference. No explicit retain — an extra one (either family) would over-retain an
        // @objc:NSObject-rooted payload by +1/extraction (issue #40 — the leak).
        Assert.Contains("SwiftMarshal.MarshalFromSwift<Dep.ForeignClass>(_value_classPtr)", csOutput);
        Assert.DoesNotContain("Arc.UnknownObjectRetain(", csOutput);
        Assert.DoesNotContain("Arc.Retain(_value_classPtr)", csOutput);
        // Sibling Failed case still emits via AnyError (well-known proxy)
        Assert.Contains("public bool TryGetFailed([MaybeNullWhen(false)] out Swift.Foundation.AnyError value)", csOutput);
        // Sentinel: the payload must NOT have collapsed to AnyType (that's the bug shape)
        Assert.DoesNotContain("out Swift.AnyType", csOutput);
    }

    [Fact]
    public void Emit_EnumCaseWithCrossModuleFrozenStructPayload_EmitsFactoryAndExtractor()
    {
        // Regression (frozen-struct variant): cross-module `.completed(payload: Dep.ForeignPoint)`
        // where the payload is a `@frozen` struct must round-trip through factory + extractor with
        // the foreign struct's namespace preserved.
        var typeDatabase = CreateTypeDatabaseWithCrossModuleFrozenStruct();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("Lib");
        var enumDecl = CreateEnumDecl("CrossModFrozenResult", moduleDecl, isFrozen: false);

        var completedCase = CreateCase("completed");
        completedCase.AssociatedValues.Add(new NamedTypeSpec("Dep.ForeignPoint") { TypeLabel = "payload" });
        enumDecl.Cases.Add(completedCase);

        var failedCase = CreateCase("failed");
        failedCase.AssociatedValues.Add(new ProtocolListTypeSpec(new[] { new NamedTypeSpec("Swift.Error") }) { TypeLabel = "error" });
        enumDecl.Cases.Add(failedCase);

        var (csOutput, _) = EmitEnum(enumDecl, typeDatabase);

        // Factory + extractor must both name the cross-module frozen struct
        Assert.Contains("Completed(Dep.ForeignPoint payload)", csOutput);
        Assert.Contains("TryGetCompleted([MaybeNullWhen(false)] out Dep.ForeignPoint value)", csOutput);
        // Sentinel: must not collapse to AnyType or IntPtr (those are non-frozen / unknown shapes)
        Assert.DoesNotContain("out Swift.AnyType", csOutput);
    }

    [Fact]
    public void Emit_EnumCaseWithCrossModuleNonFrozenStructPayload_EmitsFactoryAndExtractor()
    {
        // Regression (non-frozen-struct variant): cross-module `.completed(payload: Dep.ForeignConfig)`
        // where the payload is a non-`@frozen` struct (`ClassWithOpaquePayload` shape) must round-trip
        // through the `SwiftSafeHandle<T>` + `InitializeWithCopy` heap path with the foreign namespace
        // preserved.
        var typeDatabase = CreateTypeDatabaseWithCrossModuleNonFrozenStruct();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("Lib");
        var enumDecl = CreateEnumDecl("CrossModNonFrozenResult", moduleDecl, isFrozen: false);

        var completedCase = CreateCase("completed");
        completedCase.AssociatedValues.Add(new NamedTypeSpec("Dep.ForeignConfig") { TypeLabel = "payload" });
        enumDecl.Cases.Add(completedCase);

        var failedCase = CreateCase("failed");
        failedCase.AssociatedValues.Add(new ProtocolListTypeSpec(new[] { new NamedTypeSpec("Swift.Error") }) { TypeLabel = "error" });
        enumDecl.Cases.Add(failedCase);

        var (csOutput, _) = EmitEnum(enumDecl, typeDatabase);

        // Factory + extractor must both name the cross-module non-frozen struct
        Assert.Contains("Completed(Dep.ForeignConfig payload)", csOutput);
        Assert.Contains("TryGetCompleted([MaybeNullWhen(false)] out Dep.ForeignConfig value)", csOutput);
        // Non-frozen struct payload extracts via SafeHandle path
        Assert.Contains(".Payload.DangerousGetHandle()", csOutput);
        // Sentinel: must not collapse to AnyType
        Assert.DoesNotContain("out Swift.AnyType", csOutput);
    }

    [Fact]
    public void Emit_TupleWithUnknownElement_PassesItsOpaquePointerAndWithholdsTryGet()
    {
        // Tuple associated value where one element is unknown → resolves to AnyType (Kind=Protocol).
        // GetPInvokeArgument recurses into each tuple element; the unknown element hits the AnyType
        // branch and emits .Payload.DangerousGetHandle(). This is the (nint, AnyType) tuple-element scenario.
        var typeDatabase = CreateTypeDatabase();
        var animationModule = new ModuleTypeDatabase("VectorAnimation", "/tmp/VectorAnimation.dylib");
        typeDatabase.AddModuleDatabase(animationModule);

        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("VectorAnimation");
        var enumDecl = CreateEnumDecl("AnimationResult", moduleDecl, isFrozen: false);
        var dataCase = CreateCase("data");
        // Tuple: (Int, UnknownType) — Int is registered, UnknownType resolves to AnyType
        dataCase.AssociatedValues.Add(new TupleTypeSpec(new List<TypeSpec>
        {
            new NamedTypeSpec("Swift.Int"),
            new NamedTypeSpec("VectorAnimation.UnknownType")
        }));
        enumDecl.Cases.Add(dataCase);
        enumDecl.Cases.Add(CreateCase("none"));

        var (csOutput, _) = EmitEnum(enumDecl, typeDatabase);

        // P/Invoke signature: unknown element becomes IntPtr in the ValueTuple
        Assert.Contains("ValueTuple<nint, IntPtr> value)", csOutput);
        // Call site: known element passes directly, unknown element extracts SafeHandle payload
        Assert.Contains("value.Item2.Payload.DangerousGetHandle()", csOutput);
        // The AnyType class name should NOT appear in the P/Invoke ValueTuple
        Assert.DoesNotContain("ValueTuple<long, Swift.AnyType>", csOutput);

        // TryGet must NOT be emitted for the tuple-with-AnyType case
        Assert.DoesNotContain("TryGetData(", csOutput);
        // The dangerous extraction signature must not appear
        Assert.DoesNotContain("out Swift.AnyType", csOutput);
    }

    [Fact]
    public void Emit_EnumCaseWithDirectAnyTypePayload_SkipsTryGetMethod()
    {
        // Single associated value that resolves to AnyType (Kind=Protocol) — extraction
        // cannot round-trip: AnyType.GetTypeMetadata and MarshalToSwift both throw, and
        // SwiftSafeHandle<AnyType> would NativeMemory.Free the stackalloc'd enumCopy
        // address on dispose. EnumHandler.CaseInspection.cs:138 must skip TryGet emission.
        var typeDatabase = CreateTypeDatabase();
        var animationModule = new ModuleTypeDatabase("VectorAnimation", "/tmp/VectorAnimation.dylib");
        typeDatabase.AddModuleDatabase(animationModule);

        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("VectorAnimation");
        var enumDecl = CreateEnumDecl("AnimationResult", moduleDecl, isFrozen: false);
        var dataCase = CreateCase("data");
        // Single payload: UnknownType resolves to AnyType (module exists, type unregistered)
        dataCase.AssociatedValues.Add(new NamedTypeSpec("VectorAnimation.UnknownType"));
        enumDecl.Cases.Add(dataCase);
        enumDecl.Cases.Add(CreateCase("none"));

        var (csOutput, _) = EmitEnum(enumDecl, typeDatabase);

        // TryGet for the AnyType payload case must NOT be emitted
        Assert.DoesNotContain("TryGetData(", csOutput);
        // The unsafe out parameter that would otherwise crash must not appear
        Assert.DoesNotContain("out Swift.AnyType value", csOutput);
        // Sanity: case still participates in tag enumeration
        Assert.Contains($"Data = {enumDecl.GetCaseId(dataCase)},", csOutput);
    }

    [Fact]
    public void Emit_MultiProtocolCompositionWithUnregistered_KeepsExistentialContainer()
    {
        // 2-protocol composition but only one protocol is registered
        var typeDatabase = CreateTypeDatabaseWithProtocol("TestModule", "ImageProcessing");
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        // xcframework mode: an existential payload is prepared only by the @_cdecl case factory.
        typeDatabase.AsyncLibraryName = "TestModuleSwiftBindings";
        var enumDecl = CreateEnumDecl("MixedError", moduleDecl, isFrozen: true);

        var failedCase = CreateCase("failed");
        // Composition: ImageProcessing & UnknownProtocol (2 protocols)
        failedCase.AssociatedValues.Add(new ProtocolListTypeSpec(new[]
        {
            new NamedTypeSpec("TestModule.ImageProcessing"),
            new NamedTypeSpec("TestModule.UnknownProtocol")
        }));
        enumDecl.Cases.Add(failedCase);
        enumDecl.Cases.Add(CreateCase("none"));

        var (csOutput, _) = EmitEnum(enumDecl, typeDatabase);

        // Should keep ExistentialContainer2 (one protocol unregistered → can't build proxy)
        Assert.Contains("ExistentialContainer2", csOutput);
        // Should NOT contain a composition interface name
        Assert.DoesNotContain("IImageProcessingAndUnknownProtocol", csOutput);
    }

    [Fact]
    public void Emit_TupleWithSwiftStringAndExistential_RefusesTheDirectFactory()
    {
        // Tuple: (SwiftString, known protocol). The tuple payload declines the @_cdecl case
        // factory, which leaves only the direct path for its existential element.
        var typeDatabase = CreateTypeDatabaseWithStringAndProtocol("TestModule", "ImageProcessing");
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        // xcframework mode: an existential payload is prepared only by the @_cdecl case factory.
        typeDatabase.AsyncLibraryName = "TestModuleSwiftBindings";
        var enumDecl = CreateEnumDecl("FilterError", moduleDecl, isFrozen: true);

        var failedCase = CreateCase("invalidFilter");
        // Tuple: (String, known protocol existential)
        failedCase.AssociatedValues.Add(new TupleTypeSpec(new List<TypeSpec>
        {
            new NamedTypeSpec("Swift.String"),
            new ProtocolListTypeSpec(new[] { new NamedTypeSpec("TestModule.ImageProcessing") })
        }));
        enumDecl.Cases.Add(failedCase);
        enumDecl.Cases.Add(CreateCase("none"));

        var (csOutput, _) = EmitEnum(enumDecl, typeDatabase);

        // A projected-tuple payload has no @_cdecl case factory, and the direct path that remains
        // cannot hold the existential element's owner across the call or roll back its +1, so the
        // factory is refused rather than shipped with an unowned payload.
        Assert.DoesNotContain("FilterError InvalidFilter(", csOutput);
        Assert.Contains("no @_cdecl case factory", csOutput);
        Assert.DoesNotContain("ExistentialContainerFactory.GetOrCreate", csOutput);
    }

    [Fact]
    public void Emit_EnumCaseWithCrossModuleExistential_QualifiesInterfaceInFactoryAndTryGet()
    {
        // Task.requestParameters carries `any ParameterEncoding` from a sibling module.
        // Both the case factory and the TryGet out-parameter require the qualified interface.
        // Before the fix, GetPublicCSharpTypeNameForEnumCase built its ExistentialHandler
        // without CurrentModuleName, so GetPublicExistentialType's cross-module qualification
        // never fired and the bare `IParameterEncoding` leaked — unresolvable (CS0246) in the
        // consuming package.
        var typeDatabase = CreateTypeDatabaseWithStringAndProtocol("EncodingModule", "ParameterEncoding");
        // Register the enum's own (consuming) module so the emitter can resolve its library path.
        typeDatabase.AddModuleDatabase(new ModuleTypeDatabase("RequestModule", "/tmp/RequestModule.dylib"));
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("RequestModule");
        var enumDecl = CreateEnumDecl("Task", moduleDecl, isFrozen: false);

        var requestParametersCase = CreateCase("requestParameters");
        requestParametersCase.AssociatedValues.Add(
            new ProtocolListTypeSpec(new[] { new NamedTypeSpec("EncodingModule.ParameterEncoding") }));
        enumDecl.Cases.Add(requestParametersCase);
        enumDecl.Cases.Add(CreateCase("none"));

        var (csOutput, _) = EmitEnum(enumDecl, typeDatabase);

        // The sibling protocol's C# interface lives in the EncodingModule namespace. The factory
        // parameter and the TryGet out-param must reference it module-qualified, not bare.
        Assert.Contains("EncodingModule.IParameterEncoding", csOutput);
        // Regression guard: the bare, unqualified interface must NOT appear in the factory
        // parameter position or the TryGet out-parameter position (the exact CS0246 shape).
        Assert.DoesNotContain("(IParameterEncoding ", csOutput);
        Assert.DoesNotContain("out IParameterEncoding ", csOutput);
        // The factory BODY marshals the existential through an ExistentialContainerFactory
        // .GetOrCreate<T>(...) call whose type argument is the SAME public interface. A
        // signature-only fix leaves the body emitting a bare `GetOrCreate<IParameterEncoding>`
        // — still CS0246 in the consuming namespace. Guard the body type argument is qualified.
        Assert.DoesNotContain("GetOrCreate<IParameterEncoding>", csOutput);
        // The TryGet BODY wraps the extracted container in the sibling protocol's PROXY class,
        // which lives in the sibling's `{Module}.SwiftInterop` namespace (not `using`-imported by
        // the consumer). A bare `new ParameterEncodingProxy(...)` is CS0246 — the TryGet arm of
        // the family. It must be dotted (`EncodingModule.SwiftInterop.ParameterEncodingProxy`).
        Assert.Contains("new EncodingModule.SwiftInterop.ParameterEncodingProxy(", csOutput);
        Assert.DoesNotContain("new ParameterEncodingProxy(", csOutput);
    }

    [Fact]
    public void Emit_StandaloneSwiftStringEnumCase_UsesStringInPublicSignature()
    {
        // Standalone SwiftString (not in a tuple) → public API should use "string"
        var typeDatabase = CreateTypeDatabaseWithString();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Message", moduleDecl, isFrozen: true);

        var textCase = CreateCase("text");
        textCase.AssociatedValues.Add(new NamedTypeSpec("Swift.String"));
        enumDecl.Cases.Add(textCase);
        enumDecl.Cases.Add(CreateCase("none"));

        var (csOutput, _) = EmitEnum(enumDecl, typeDatabase);

        // Factory: public signature uses "string"
        Assert.Contains("public static unsafe Message Text(string value)", csOutput);
        // Body: converts string → SwiftString for P/Invoke
        Assert.Contains("using var __value = new SwiftString(value);", csOutput);
        // TryGet: out parameter uses "string"
        Assert.Contains("out string value", csOutput);
        // TryGet body: converts SwiftString → string via .ToString()
        Assert.Contains(".ToString()", csOutput);
    }

    [Fact]
    public void Emit_ImmutableTagBasedEnum_EmitsLazyCachedCaseProperties()
    {
        // Step 3c: immutable non-RawRepresentable class-based enums should also cache.
        // Uses a payload case to keep it class-based (step 3b makes bare no-payload enums C# enums).
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Status", moduleDecl, isFrozen: false);
        var dataCase = CreateCase("data");
        dataCase.AssociatedValues.Add(new NamedTypeSpec("Swift.Int"));
        enumDecl.Cases.Add(dataCase);
        enumDecl.Cases.Add(CreateCase("active"));
        enumDecl.Cases.Add(CreateCase("inactive"));

        var (csOutput, _) = EmitEnum(enumDecl, typeDatabase);

        // Should emit Lazy<T> backing field for each no-payload case
        Assert.Contains("private static readonly Lazy<Status> _lazy_active", csOutput);
        Assert.Contains("private static readonly Lazy<Status> _lazy_inactive", csOutput);
        // Should set _isCachedSingleton
        Assert.Contains("_isCachedSingleton = true", csOutput);
        // Should emit arrow property
        Assert.Contains("public static Status Active => _lazy_active.Value;", csOutput);
    }

    [Fact]
    public void Emit_EnumWithMutatingMethod_DoesNotCacheCases()
    {
        // Step 3c: enums with mutating methods must NOT cache (mutation poisoning).
        // Uses a payload case to keep it class-based (step 3b makes bare no-payload enums C# enums).
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Status", moduleDecl, isFrozen: false);
        var dataCase = CreateCase("data");
        dataCase.AssociatedValues.Add(new NamedTypeSpec("Swift.Int"));
        enumDecl.Cases.Add(dataCase);
        enumDecl.Cases.Add(CreateCase("active"));
        enumDecl.Cases.Add(CreateCase("inactive"));

        // Add a mutating method
        var mutateMethod = new MethodDecl
        {
            Name = "toggle",
            MangledName = "$s10TestModule6StatusO6toggleyyF",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            IsMutating = true,
            CSSignature = new List<ArgumentDecl>
            {
                new()
                {
                    SwiftTypeSpec = new TupleTypeSpec(new List<TypeSpec>()),
                    Name = string.Empty,
                    PrivateName = string.Empty,
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = null,
                    ModuleDecl = moduleDecl
                }
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = enumDecl,
            ModuleDecl = moduleDecl,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false
        };
        enumDecl.Methods.Add(mutateMethod);

        var (csOutput, _) = EmitEnum(enumDecl, typeDatabase);

        // Should NOT emit Lazy<T> (per-access construction preserved)
        Assert.DoesNotContain("Lazy<Status>", csOutput);
        Assert.DoesNotContain("_isCachedSingleton = true", csOutput);
        // Should still emit case properties (just not cached)
        Assert.Contains("public static Status Active", csOutput);
    }

    [Fact]
    public void Emit_EnumWithWritableProperty_DoesNotCacheCases()
    {
        // Step 3c: enums with writable instance properties must NOT cache (mutation poisoning)
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Status", moduleDecl, isFrozen: false);
        enumDecl.Cases.Add(CreateCase("active"));
        enumDecl.Cases.Add(CreateCase("inactive"));

        // Add a writable instance property
        enumDecl.Properties.Add(new PropertyDecl
        {
            Name = "label",
            SwiftTypeSpec = new NamedTypeSpec("Swift.Int"),
            IsStatic = false,
            HasStorage = false,
            Accessors = new List<AccessorDecl>
            {
                new GetAccessorDecl
                {
                    Method = new MethodDecl
                    {
                        Name = "label_Get",
                        MangledName = "$s10TestModule6StatusO5labelSivg",
                        MethodType = MethodType.Instance,
                        IsConstructor = false,
                        CSSignature = new List<ArgumentDecl>
                        {
                            new()
                            {
                                SwiftTypeSpec = new NamedTypeSpec("Swift.Int"),
                                Name = string.Empty,
                                PrivateName = string.Empty,
                                IsInOut = false,
                                IsGeneric = false,
                                ParentDecl = null,
                                ModuleDecl = moduleDecl
                            }
                        },
                        GenericParameters = new List<GenericArgumentDecl>(),
                        ParentDecl = enumDecl,
                        ModuleDecl = moduleDecl,
                        Throws = false,
                        IsAsync = false,
                        IsSynthesizedAccessor = false
                    }
                },
                new SetAccessorDecl
                {
                    Method = new MethodDecl
                    {
                        Name = "label_Set",
                        MangledName = "$s10TestModule6StatusO5labelSivs",
                        MethodType = MethodType.Instance,
                        IsConstructor = false,
                        CSSignature = new List<ArgumentDecl>
                        {
                            new()
                            {
                                SwiftTypeSpec = new TupleTypeSpec(new List<TypeSpec>()),
                                Name = string.Empty,
                                PrivateName = string.Empty,
                                IsInOut = false,
                                IsGeneric = false,
                                ParentDecl = null,
                                ModuleDecl = moduleDecl
                            },
                            new()
                            {
                                SwiftTypeSpec = new NamedTypeSpec("Swift.Int"),
                                Name = "newValue",
                                PrivateName = "newValue",
                                IsInOut = false,
                                IsGeneric = false,
                                ParentDecl = null,
                                ModuleDecl = moduleDecl
                            }
                        },
                        GenericParameters = new List<GenericArgumentDecl>(),
                        ParentDecl = enumDecl,
                        ModuleDecl = moduleDecl,
                        Throws = false,
                        IsAsync = false,
                        IsSynthesizedAccessor = false
                    }
                }
            },
            ParentDecl = enumDecl,
            ModuleDecl = moduleDecl
        });

        var (csOutput, _) = EmitEnum(enumDecl, typeDatabase);

        // BX2: no-payload enum with writable property → simple enum (not class-based)
        Assert.Contains("public enum Status : int", csOutput);
        // Getter emitted as extension, setter skipped
        Assert.Contains("GetLabel(this Status self)", csOutput);
        Assert.DoesNotContain("SetLabel", csOutput);
    }

    [Fact]
    public void Emit_ClassBasedEnum_EmitsDisposalGuard()
    {
        // Step 3c: all class-based enums should emit _isCachedSingleton field and disposal guard.
        // Uses a payload case to keep it class-based (step 3b makes bare no-payload enums C# enums).
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Status", moduleDecl, isFrozen: false);
        var dataCase = CreateCase("data");
        dataCase.AssociatedValues.Add(new NamedTypeSpec("Swift.Int"));
        enumDecl.Cases.Add(dataCase);
        enumDecl.Cases.Add(CreateCase("active"));

        var (csOutput, _) = EmitEnum(enumDecl, typeDatabase);

        // Should emit the _isCachedSingleton field (with pragma to suppress CS0649 when not cached)
        Assert.Contains("internal bool _isCachedSingleton;", csOutput);
        Assert.Contains("#pragma warning disable CS0649", csOutput);
        // Dispose should check _isCachedSingleton and early-return for cached singletons.
        Assert.Contains("if (_isCachedSingleton) return;", csOutput);
        // Finding 56(b): no per-wrapper ~Status() finalizer (the payload SafeHandle releases the
        // value); the singleton guard now lives solely in Dispose, which delegates to the payload.
        Assert.DoesNotContain("~Status()", csOutput);
        Assert.Contains("_payload.Dispose();", csOutput);
    }

    private static TypeDatabase CreateTypeDatabaseWithStringAndProtocol(string protocolModule, string protocolName)
    {
        var typeDatabase = new TypeDatabase();
        var swiftModule = new ModuleTypeDatabase("Swift", "/usr/lib/swift/libswiftCore.dylib");
        swiftModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("Swift.Int"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.NIntType,
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Swift.Int"),
                MetadataAccessor = "$sSiMa",
                Flags = TypeRecordFlags.Frozen,
                Kind = TypeRecordKind.Struct
            });
        swiftModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("Swift.Bool"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("System", "Boolean"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Swift.Bool"),
                MetadataAccessor = "$sSbMa",
                Flags = TypeRecordFlags.Frozen,
                Kind = TypeRecordKind.Struct
            });
        swiftModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("Swift.String"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("Swift", "SwiftString"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Swift.String"),
                MetadataAccessor = "$sSSMa",
                Flags = TypeRecordFlags.Frozen,
                Kind = TypeRecordKind.Struct
            });
        typeDatabase.AddModuleDatabase(swiftModule);

        var testModuleDb = new ModuleTypeDatabase(protocolModule, $"/tmp/{protocolModule}.dylib");
        testModuleDb.RegisterType(
            SwiftTypeName.FromModuleQualifiedName($"{protocolModule}.{protocolName}"),
            new TypeRecord
            {
                // The generated C# namespace uses the Swift module name directly.
                // The cross-module qualification gate compares the protocol's emission
                // namespace against the consuming enum's raw module name, so a spurious prefix
                // makes a same-module reference read as cross-module.
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName(protocolModule, $"I{protocolName}"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"{protocolModule}.{protocolName}"),
                MetadataAccessor = $"$s{protocolModule}{protocolName}Ma",
                Flags = TypeRecordFlags.None,
                Kind = TypeRecordKind.Protocol
            });
        typeDatabase.AddModuleDatabase(testModuleDb);

        return typeDatabase;
    }

    // --- Simple enum in tuple metadata: uses GetTypeMetadataOrThrow, NOT SwiftObjectHelper ---

    [Fact]
    public void Emit_TupleWithSimpleEnumElement_EmitsGetTypeMetadataOrThrow_NotSwiftObjectHelper()
    {
        // Reproduces a CS0315 bug: a simple enum used in a tuple associated value. The emitter
        // must use GetTypeMetadataOrThrow<nint>() (matching the Swift ABI backing type),
        // not SwiftObjectHelper<T> (requires ISwiftObject).
        var typeDatabase = CreateTypeDatabase();
        var foundationModule = new ModuleTypeDatabase("Foundation", "/System/Library/Frameworks/Foundation.framework/Foundation");
        foundationModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("Foundation.URLSessionWebSocketTask.CloseCode"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("Foundation", "NSUrlSessionWebSocketCloseCode"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Foundation.URLSessionWebSocketTask.CloseCode"),
                MetadataAccessor = string.Empty,
                Flags = TypeRecordFlags.Frozen | TypeRecordFlags.SimpleEnum,
                Kind = TypeRecordKind.Enum,
                RawValueTypeName = "Int"
            });
        typeDatabase.AddModuleDatabase(foundationModule);

        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("WebSocketEvent", moduleDecl, isFrozen: false);
        var disconnectedCase = CreateCase("disconnected");
        // Tuple: (CloseCode, Int) — CloseCode is a simple enum
        disconnectedCase.AssociatedValues.Add(new TupleTypeSpec(new List<TypeSpec>
        {
            new NamedTypeSpec("Foundation.URLSessionWebSocketTask.CloseCode"),
            new NamedTypeSpec("Swift.Int")
        }));
        enumDecl.Cases.Add(disconnectedCase);
        enumDecl.Cases.Add(CreateCase("connected"));

        var (csOutput, _) = EmitEnum(enumDecl, typeDatabase);

        // Simple enum element uses GetTypeMetadataOrThrow with the Swift ABI backing type
        Assert.Contains("TypeMetadata.GetTypeMetadataOrThrow<nint>()", csOutput);
        // Must NOT use SwiftObjectHelper (requires ISwiftObject — invalid for .NET enums)
        Assert.DoesNotContain("SwiftObjectHelper<Foundation.NSUrlSessionWebSocketCloseCode>", csOutput);
    }

    [Fact]
    public void Emit_TupleWithUInt8SimpleEnum_EmitsGetTypeMetadataOrThrow_Byte()
    {
        // Verifies that a simple enum with UInt8 backing type uses byte metadata, not nint.
        var typeDatabase = CreateTypeDatabase();
        var testModule2 = new ModuleTypeDatabase("OtherModule", "/tmp/OtherModule.dylib");
        testModule2.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("OtherModule.SmallEnum"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("OtherModule", "SmallEnum"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("OtherModule.SmallEnum"),
                MetadataAccessor = "$s11OtherModule9SmallEnumOMa",
                Flags = TypeRecordFlags.Frozen | TypeRecordFlags.SimpleEnum,
                Kind = TypeRecordKind.Enum,
                RawValueTypeName = "UInt8"
            });
        typeDatabase.AddModuleDatabase(testModule2);

        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Container", moduleDecl, isFrozen: false);
        var dataCase = CreateCase("data");
        dataCase.AssociatedValues.Add(new TupleTypeSpec(new List<TypeSpec>
        {
            new NamedTypeSpec("OtherModule.SmallEnum"),
            new NamedTypeSpec("Swift.Int")
        }));
        enumDecl.Cases.Add(dataCase);
        enumDecl.Cases.Add(CreateCase("empty"));

        var (csOutput, _) = EmitEnum(enumDecl, typeDatabase);

        // UInt8-backed simple enum should use byte metadata, not nint
        Assert.Contains("TypeMetadata.GetTypeMetadataOrThrow<byte>()", csOutput);
        Assert.DoesNotContain("SwiftObjectHelper<OtherModule.SmallEnum>", csOutput);
    }

    /// <summary>
    /// An <c>@objc</c> enum is stored as its raw value and must be read whole at the raw type's
    /// width, alone or as a tuple element: the one-byte tag width returns the low byte (17011 read
    /// back as 115). Only the parse's <c>@objc</c> declaration makes that certain, including one
    /// nested in an extension of another module's type. A bare record of any module, Apple's
    /// included, or a parsed extension of a non-<c>@objc</c> foreign enum, may be a plain
    /// <c>enum E: Int</c> from a database older than <c>rawValueCrossesAsCaseTag</c>, stored as a
    /// one-byte tag, so it keeps the stored-tag read.
    /// </summary>
    [Theory]
    [InlineData("OwnModule.Code", true, "Int", "long", true, true)]
    [InlineData("OwnModule.Code", true, "Int", "long", false, true)]
    [InlineData("OwnModule.Code", true, "UInt16", "ushort", true, true)]
    [InlineData("Ext.Host.Code", true, "Int", "long", false, true)]
    [InlineData("Ext.Code", false, "Int", "long", true, false)]
    [InlineData("Foundation.Code", false, "Int32", "int", false, false)]
    [InlineData("OtherModule.Code", false, "Int", "long", true, false)]
    [InlineData("OtherModule.Code", false, "Int", "long", false, false)]
    public void Emit_RawValueCrossingEnumPayload_ReadsTheRawValueOnlyForAnObjCEnumTheParseDeclares(
        string recordName, bool declaredHere, string rawValueType, string csScalar, bool inTuple, bool readsRawValue)
    {
        var typeDatabase = CreateTypeDatabase();
        var recordModule = recordName.Substring(0, recordName.IndexOf('.'));
        var csNamespace = recordName.Substring(0, recordName.LastIndexOf('.'));
        var enumModule = new ModuleTypeDatabase(recordModule, $"/tmp/{recordModule}.dylib");
        enumModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName(recordName),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName(csNamespace, "Code"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName(recordName),
                MetadataAccessor = "$s4Code4CodeOMa",
                Flags = TypeRecordFlags.SimpleEnum,
                Kind = TypeRecordKind.Enum,
                RawValueTypeName = rawValueType,
            });
        typeDatabase.AddModuleDatabase(enumModule);
        if (recordModule != "OwnModule")
            typeDatabase.AddModuleDatabase(new ModuleTypeDatabase("OwnModule", "/tmp/OwnModule.dylib"));

        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("OwnModule");
        if (recordName == "Ext.Code")
        {
            // The parse keeps an extension of a foreign enum under the foreign name, not @objc.
            var extended = CreateEnumDecl("Code", moduleDecl, isFrozen: false);
            extended.SwiftTypeName = SwiftTypeName.FromModuleQualifiedName(recordName);
            extended.RawValueTypeName = rawValueType;
            moduleDecl.Types.Add(extended);
        }
        if (declaredHere)
        {
            // The parse's own declaration; an extension of a foreign type stands as its nesting decl.
            var code = CreateEnumDecl("Code", moduleDecl, isFrozen: false);
            code.SwiftTypeName = SwiftTypeName.FromModuleQualifiedName(recordName);
            code.RawValueTypeName = rawValueType;
            code.IsObjC = true;
            if (recordName.StartsWith("Ext.", StringComparison.Ordinal))
            {
                var host = CreateEnumDecl("Host", moduleDecl, isFrozen: false);
                host.SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Ext.Host");
                host.Types.Add(code);
                moduleDecl.Types.Add(host);
            }
            else
            {
                moduleDecl.Types.Add(code);
            }
        }
        var enumDecl = CreateEnumDecl("Outcome", moduleDecl, isFrozen: false);
        var failed = CreateCase("failed");
        failed.AssociatedValues.Add(inTuple
            ? new TupleTypeSpec(new List<TypeSpec> { new NamedTypeSpec(recordName), new NamedTypeSpec("Swift.Int") })
            : new NamedTypeSpec(recordName));
        enumDecl.Cases.Add(failed);
        enumDecl.Cases.Add(CreateCase("succeeded"));

        var (csOutput, _) = EmitEnum(enumDecl, typeDatabase);

        var read = csOutput.Replace("global::", string.Empty);
        var cast = $@"value0? = \({Regex.Escape(csNamespace)}\.Code\)\(\*";
        if (readsRawValue)
            Assert.Matches($@"{cast}\({csScalar}\*\)\(enumCopy", read);
        else
            Assert.Matches($@"{cast}\(?enumCopy", read);
    }

    /// <summary>
    /// A record that says how Swift stores the enum (<see cref="TypeRecord.SimpleEnumStorage"/>) is
    /// read at that width with no parse of the enum: an <c>@objc</c> enum of a dependency or an
    /// Apple NS_ENUM, stored as its raw value, is read whole, and a plain Swift enum of a dependency,
    /// stored as its tag, keeps the tag read even when its raw value is integral.
    /// </summary>
    [Theory]
    [InlineData("OtherModule.Code", SimpleEnumStorage.RawValue, "Int", "long", true, true)]
    [InlineData("OtherModule.Code", SimpleEnumStorage.RawValue, "Int", "long", false, true)]
    [InlineData("Foundation.Code", SimpleEnumStorage.RawValue, "Int", "long", true, true)]
    [InlineData("Foundation.Code", SimpleEnumStorage.RawValue, "UInt8", "byte", false, true)]
    [InlineData("OtherModule.Code", SimpleEnumStorage.CaseTag, "Int", "long", true, false)]
    [InlineData("OtherModule.Code", SimpleEnumStorage.CaseTag, "Int", "long", false, false)]
    public void Emit_SimpleEnumPayload_ReadsAtTheWidthItsRecordSaysSwiftStoresIt(
        string recordName, SimpleEnumStorage storage, string rawValueType, string csScalar, bool inTuple, bool readsRawValue)
    {
        var typeDatabase = CreateTypeDatabase();
        var recordModule = recordName.Substring(0, recordName.IndexOf('.'));
        var csNamespace = recordName.Substring(0, recordName.LastIndexOf('.'));
        var enumModule = new ModuleTypeDatabase(recordModule, $"/tmp/{recordModule}.dylib");
        enumModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName(recordName),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName(csNamespace, "Code"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName(recordName),
                MetadataAccessor = "$s4Code4CodeOMa",
                Flags = TypeRecordFlags.SimpleEnum,
                Kind = TypeRecordKind.Enum,
                RawValueTypeName = rawValueType,
                SimpleEnumStorage = storage,
            });
        typeDatabase.AddModuleDatabase(enumModule);
        typeDatabase.AddModuleDatabase(new ModuleTypeDatabase("OwnModule", "/tmp/OwnModule.dylib"));

        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("OwnModule");
        var enumDecl = CreateEnumDecl("Outcome", moduleDecl, isFrozen: false);
        var failed = CreateCase("failed");
        failed.AssociatedValues.Add(inTuple
            ? new TupleTypeSpec(new List<TypeSpec> { new NamedTypeSpec(recordName), new NamedTypeSpec("Swift.Int") })
            : new NamedTypeSpec(recordName));
        enumDecl.Cases.Add(failed);
        enumDecl.Cases.Add(CreateCase("succeeded"));

        var (csOutput, _) = EmitEnum(enumDecl, typeDatabase);

        var read = csOutput.Replace("global::", string.Empty);
        var cast = $@"value0? = \({Regex.Escape(csNamespace)}\.Code\)\(\*";
        if (readsRawValue)
            Assert.Matches($@"{cast}\({csScalar}\*\)\(enumCopy", read);
        else
            Assert.Matches($@"{cast}\(?enumCopy", read);
    }

    [Theory]
    [InlineData("CGFloat", "double")]
    [InlineData("Double", "double")]
    [InlineData("Float", "float")]
    public void Emit_FloatingPointRawValueEnum_EmitsCorrectCSharpType(string swiftRawType, string expectedCSharpType)
    {
        // CGFloat/Double/Float raw value enums must map to the correct C# type
        // in FromRawValue signatures (not fall through to the Swift name).
        // Reproduces: an enum with CGFloat raw value.
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("RotationMode", moduleDecl, isFrozen: false);
        enumDecl.RawValueTypeName = swiftRawType;
        enumDecl.Cases.Add(CreateCase("auto"));
        enumDecl.Cases.Add(CreateCase("manual"));
        enumDecl.Methods.Add(CreateTypedRawValueInitializer(enumDecl, moduleDecl, $"Swift.{swiftRawType}"));

        var (csOutput, _) = EmitEnum(enumDecl, typeDatabase);

        // FromRawValue must use the C# type, not the Swift name
        Assert.Contains($"FromRawValue({expectedCSharpType} rawValue)", csOutput);
        Assert.DoesNotContain($"FromRawValue({swiftRawType} rawValue)", csOutput);
    }

    [Theory]
    [InlineData("Double", "double")]
    [InlineData("CGFloat", "double")]
    [InlineData("Float", "float")]
    public void Emit_NonFrozenBlittableRawValueEnum_WrapperConstructsCasesAndRawValues(string swiftRawType, string expectedCSharpType)
    {
        // ABI JSON lacks actual raw values, so ordinal-based FromRawValue(i) fails
        // for enums with non-sequential raw values (e.g., Unit: TimeInterval where seconds=1).
        // When a wrapper library is available, CaseByIndex constructs cases directly.
        var typeDatabase = CreateTypeDatabase();
        typeDatabase.AsyncLibraryName = "TestModuleSwiftBindings";
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Unit", moduleDecl, isFrozen: false);
        enumDecl.RawValueTypeName = swiftRawType;
        enumDecl.Cases.Add(CreateCase("seconds"));
        enumDecl.Cases.Add(CreateCase("milliseconds"));
        enumDecl.Methods.Add(CreateTypedRawValueInitializer(enumDecl, moduleDecl, $"Swift.{swiftRawType}"));

        var (csOutput, swiftOutput) = EmitEnum(enumDecl, typeDatabase);

        // Static case properties must use CaseByIndex, NOT FromRawValue(ordinal)
        Assert.Contains("PInvoke_CaseByIndex(0)", csOutput);
        Assert.Contains("PInvoke_CaseByIndex(1)", csOutput);
        Assert.DoesNotContain("FromRawValue(0)", csOutput);
        Assert.DoesNotContain("FromRawValue(1)", csOutput);
        // CaseByIndex P/Invoke must target the wrapper library
        Assert.Contains("TestModuleSwiftBindings", csOutput);
        Assert.Contains("CaseByIndex", csOutput);
        // FromRawValue method itself must still exist for user code
        Assert.Contains($"FromRawValue({expectedCSharpType} rawValue)", csOutput);
        // Swift wrapper must emit CaseByIndex function
        Assert.Contains("SBW_TestModule_Unit_CaseByIndex", swiftOutput);
        Assert.Contains("case 0: value = .seconds", swiftOutput);
        Assert.Contains("case 1: value = .milliseconds", swiftOutput);

        // Swift wrapper must emit @_cdecl function for init(rawValue:)
        Assert.Contains("@_cdecl(\"SBW_TestModule_Unit_InitWithRawValue\")", swiftOutput);
        var expectedSwiftRawType = swiftRawType is "Float" or "Double" ? $"Swift.{swiftRawType}" : swiftRawType;
        Assert.Contains($"_ rawValue: {expectedSwiftRawType}", swiftOutput);
        Assert.Contains("TestModule.Unit(rawValue: rawValue)", swiftOutput);
        Assert.Contains("Swift.MemoryLayout<TestModule.Unit?>.size", swiftOutput);

        // C# P/Invoke must target the wrapper with Cdecl, not the raw mangled symbol
        Assert.Contains("PInvoke_InitWithRawValue_Wrapper((IntPtr)resultBuffer, rawValue)", csOutput);
        Assert.Contains("TestModuleSwiftBindings", csOutput);
        Assert.Contains("SBW_TestModule_Unit_InitWithRawValue", csOutput);
        Assert.Contains($"IntPtr resultPtr, {expectedCSharpType} rawValue", csOutput);
        // Must NOT contain SwiftIndirectResult (that's the direct P/Invoke pattern)
        Assert.DoesNotContain("SwiftIndirectResult", csOutput);
    }

    [Fact]
    public void Emit_NonFrozenBlittableRawValueEnum_WithoutWrapperUsesDirectRawValueAndCaseTags()
    {
        // Without wrapper library, non-frozen blittable enum falls back to direct P/Invoke
        var typeDatabase = CreateTypeDatabase();
        // AsyncLibraryName NOT set — no wrapper lib
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Unit", moduleDecl, isFrozen: false);
        enumDecl.RawValueTypeName = "Double";
        enumDecl.Cases.Add(CreateCase("seconds"));
        enumDecl.Cases.Add(CreateCase("milliseconds"));
        enumDecl.Methods.Add(CreateTypedRawValueInitializer(enumDecl, moduleDecl, "Swift.Double"));

        var (csOutput, swiftOutput) = EmitEnum(enumDecl, typeDatabase);

        // Without wrapper lib, no @_cdecl wrapper
        Assert.DoesNotContain("SBW_TestModule_Unit_InitWithRawValue", swiftOutput);
        // Falls back to direct SwiftIndirectResult P/Invoke
        Assert.Contains("SwiftIndirectResult", csOutput);

        // Without a wrapper library each case is built from its tag: the ABI JSON carries no raw
        // values, so seconds (an ordinal of 0) is not FromRawValue(0).
        Assert.DoesNotMatch(@"FromRawValue\(\d+\)", csOutput);
        Assert.Contains("DestructiveInjectEnumTag", MemberBody(csOutput, "_lazy_seconds"));
        Assert.DoesNotContain("CaseByIndex", csOutput);
    }

    [Fact]
    public void Emit_CGFloatRawValueEnum_DoesNotEmitAsSimpleEnum()
    {
        // CGFloat is not integral — must NOT emit as C# enum value type
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("RotationMode", moduleDecl, isFrozen: true);
        enumDecl.RawValueTypeName = "CGFloat";
        enumDecl.Cases.Add(CreateCase("auto"));
        enumDecl.Cases.Add(CreateCase("manual"));
        enumDecl.Methods.Add(CreateTypedRawValueInitializer(enumDecl, moduleDecl, "Swift.CGFloat"));

        var (csOutput, _) = EmitEnum(enumDecl, typeDatabase);

        // Must NOT be a C# enum (CGFloat is not integral)
        Assert.DoesNotContain("public enum RotationMode", csOutput);
        // Must be class-based
        Assert.Contains("class RotationMode", csOutput);
    }

    // === BX2: New tests for simple enum expansion ===

    [Fact]
    public void CanSafelyEmitAsSimpleEnum_WithIncompatibleInstanceMethod_ReturnsTrue()
    {
        // BX2: Incompatible instance methods are skipped, not blocking
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Direction", moduleDecl, isFrozen: false);
        enumDecl.Cases.Add(CreateCase("north"));
        // Add method with unsupported param type (Hasher)
        enumDecl.Methods.Add(new MethodDecl
        {
            Name = "doSomething",
            MangledName = "$s10TestModule9DirectionO11doSomethingyyF",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                new() { SwiftTypeSpec = new TupleTypeSpec(new List<TypeSpec>()), Name = "", PrivateName = "", IsInOut = false, IsGeneric = false, ParentDecl = null, ModuleDecl = moduleDecl },
                new() { SwiftTypeSpec = new NamedTypeSpec("SomeModule.ComplexType"), Name = "arg", PrivateName = "arg", IsInOut = false, IsGeneric = false, ParentDecl = null, ModuleDecl = moduleDecl }
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = enumDecl, ModuleDecl = moduleDecl, Throws = false, IsAsync = false, IsSynthesizedAccessor = false
        });

        Assert.True(EnumHandler.CanSafelyEmitAsSimpleEnum(enumDecl));
    }

    [Fact]
    public void Emit_FrozenSimpleEnum_ProjectsMembersAndTheirWrapperCalls()
    {
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Status", moduleDecl, isFrozen: true);
        enumDecl.Cases.Add(CreateCase("active"));
        enumDecl.Cases.Add(CreateCase("inactive"));
        enumDecl.Properties.Add(CreateInstanceIntProperty("priority", enumDecl, moduleDecl));
        enumDecl.Properties.Add(CreateInstanceStringProperty("label", enumDecl, moduleDecl));
        enumDecl.Properties.Add(CreateStaticIntProperty("count", enumDecl, moduleDecl));
        enumDecl.Methods.Add(CreateStaticMethod("defaultStatus", enumDecl, moduleDecl));
        enumDecl.Methods.Add(CreateStaticMethodWithEnumParam("isValid", enumDecl, moduleDecl));

        var (csOutput, swiftOutput) = EmitEnum(enumDecl, typeDatabase);

        Assert.Contains("public enum Status : int", csOutput);
        var extensions = GetStatusExtensions(csOutput);
        var priority = GetExtensionMethod(extensions, "GetPriority");
        Assert.Contains("GetPriority(this Status self)", priority);
        Assert.Contains("PInvoke_GetPriority((int)self)", priority);
        var priorityImport = GetExtensionMethod(extensions, "PInvoke_GetPriority");
        Assert.Contains("LibraryImport(", priorityImport);
        Assert.Contains("EntryPoint =", priorityImport);
        Assert.Contains("__sbSelf.priority", GetSwiftWrapper(swiftOutput, "_sbw_Status_get_priority"));

        var label = GetExtensionMethod(extensions, "GetLabel");
        Assert.Contains("GetLabel(this Status self)", label);
        Assert.Contains("Utf8Slice", label);
        Assert.Contains("Encoding.UTF8.GetString", label);
        Assert.Contains("PInvoke_SBW_Free", label);
        var labelWrapper = GetSwiftWrapper(swiftOutput, "_sbw_Status_get_label");
        Assert.Contains("SBW_Utf8Slice", labelWrapper);
        Assert.Contains("UnsafeMutableRawPointer", labelWrapper);

        var defaultStatus = GetExtensionMethod(extensions, "DefaultStatus");
        Assert.Contains("public static Status DefaultStatus()", defaultStatus);
        Assert.Contains("(Status)PInvoke_DefaultStatus()", defaultStatus);
        var isValid = GetExtensionMethod(extensions, "IsValid");
        Assert.Contains("IsValid(Status", isValid);
        Assert.Contains("(int)value", isValid);
        Assert.Contains("Count => PInvoke_GetCount()", GetExtensionProperty(extensions, "Count"));
    }

    [Fact]
    public void Emit_RawRepresentableEnumPropertyGetter_UsesTagSwitchNotRawValue()
    {
        // Regression: RawRepresentable enum property getters used a rawValue: force-unwrap
        // (init(rawValue:)!), which crashes on any scalar the enum can't reconstruct. The
        // reconstruction must instead go through a switch. This fixture sets no explicit raw
        // values, so the per-case scalar is Swift's auto-increment (0,1,2...); explicit
        // integer-raw-value coverage (where the scalar IS the Swift raw value) lives in the
        // Emit_IntRawValueEnum_* tests below.
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Status", moduleDecl, isFrozen: true);
        enumDecl.RawValueTypeName = "Int32";
        enumDecl.Cases.Add(CreateCase("success"));
        enumDecl.Cases.Add(CreateCase("authFailed"));
        enumDecl.Cases.Add(CreateCase("itemNotFound"));
        enumDecl.Methods.Add(CreateRawValueInitializer(enumDecl, moduleDecl));
        enumDecl.Properties.Add(CreateInstanceIntProperty("errorCode", enumDecl, moduleDecl));

        var (csOutput, swiftOutput) = EmitEnum(enumDecl, typeDatabase);

        // Property getter Swift wrapper must use switch, NOT rawValue: force-unwrap
        Assert.DoesNotContain("rawValue: tag)!", swiftOutput);
        Assert.DoesNotContain("rawValue: Int32(tag))!", swiftOutput);
        // Must use switch-based reconstruction
        Assert.Contains("guard let __sbSelf = __sbCaseOf_TestModule_", swiftOutput);
        Assert.Contains("case 0: return .success as ", swiftOutput);
        Assert.Contains("case 1: return .authFailed as ", swiftOutput);
        Assert.Contains("case 2: return .itemNotFound as ", swiftOutput);
    }

    [Fact]
    public void Emit_RawRepresentableEnumMethodReturn_UsesTagSwitchNotRawValue()
    {
        // Regression: methods returning a RawRepresentable enum must go through the same
        // switch-based enum-to-scalar conversion as the input path, not a bare
        // result.rawValue access. This fixture sets no explicit raw values, so the per-case
        // scalar is Swift's auto-increment (0,1,2...); explicit integer-raw-value coverage
        // (where the scalar IS the Swift raw value) lives in the Emit_IntRawValueEnum_* tests below.
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Status", moduleDecl, isFrozen: true);
        enumDecl.RawValueTypeName = "Int32";
        enumDecl.Cases.Add(CreateCase("success"));
        enumDecl.Cases.Add(CreateCase("authFailed"));
        enumDecl.Cases.Add(CreateCase("itemNotFound"));
        enumDecl.Methods.Add(CreateRawValueInitializer(enumDecl, moduleDecl));
        enumDecl.Methods.Add(CreateStaticMethod("getCurrent", enumDecl, moduleDecl));

        var (csOutput, swiftOutput) = EmitEnum(enumDecl, typeDatabase);

        // Return path must use switch on result, NOT result.rawValue
        Assert.DoesNotContain("result.rawValue", swiftOutput);
        // Must use switch-based enum-to-tag conversion
        Assert.Contains("(truncatingIfNeeded: __sbIndexOf_TestModule_", swiftOutput);
        Assert.Contains("case .success: return 0", swiftOutput);
        Assert.Contains("case .authFailed: return 1", swiftOutput);
        Assert.Contains("case .itemNotFound: return 2", swiftOutput);
    }

    [Fact]
    public void Emit_SimpleEnumWithDescription_EmitsGetDescription()
    {
        // BX2: CustomStringConvertible.description → GetDescription extension
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Status", moduleDecl, isFrozen: true);
        enumDecl.Cases.Add(CreateCase("active"));
        enumDecl.Cases.Add(CreateCase("inactive"));
        enumDecl.Conformances.Add(new TypeConformance(
            enumDecl.SwiftTypeName,
            SwiftTypeName.FromModuleQualifiedName("Swift.CustomStringConvertible"),
            ""));
        enumDecl.Properties.Add(CreateInstanceStringProperty("description", enumDecl, moduleDecl));

        var (csOutput, _) = EmitEnum(enumDecl, typeDatabase);

        Assert.Contains("public enum Status : int", csOutput);
        Assert.Contains("GetDescription(this Status self)", csOutput);
    }

    [Fact]
    public void Emit_SimpleEnumWithOptionalStringProperty_EmitsNullableGetter()
    {
        // LocalizedError conformance: errorDescription etc. return `String?`. The simple-enum
        // extension emitter must accept Optional<Swift.String> and emit a `string?`-returning
        // extension method whose Swift wrapper returns `UnsafeMutableRawPointer?` (nil = None).
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("MyError", moduleDecl, isFrozen: true);
        enumDecl.Cases.Add(CreateCase("permissionDenied"));
        enumDecl.Cases.Add(CreateCase("unknown"));
        enumDecl.Properties.Add(CreateInstanceOptionalStringProperty("errorDescription", enumDecl, moduleDecl));

        var (csOutput, swiftOutput) = EmitEnum(enumDecl, typeDatabase);

        Assert.Contains("public enum MyError : int", csOutput);
        // C# extension returns string?, checks IntPtr.Zero → null
        Assert.Contains("string? GetErrorDescription(this MyError self)", csOutput);
        Assert.Contains("if (resultPtr == IntPtr.Zero) return null;", csOutput);
        Assert.Contains("Encoding.UTF8.GetString", csOutput);
        Assert.Contains("PInvoke_SBW_Free", csOutput);
        // Swift wrapper returns nullable pointer and guards for nil
        Assert.Contains("Swift.UnsafeMutableRawPointer?", swiftOutput);
        Assert.Contains("guard let result: Swift.String", swiftOutput);
        Assert.Contains("else { return nil }", swiftOutput);
    }

    /// <summary>
    /// A floored simple enum's pure C# helpers live in its extensions class, which carries none of
    /// the enum's attributes. Each helper names the enum, so each advertises the enum's floor (CA1416
    /// reports it in the binding otherwise), and the arms that name a case floored above the enum run
    /// under a CA1416 suppression: they map constants and reach nothing the OS may lack.
    /// </summary>
    private static MethodDecl CreateEnumMethod(string name, EnumDecl enumDecl, ModuleDecl moduleDecl,
        string returnType, MethodType methodType, params string[] parameterTypes)
    {
        var signature = new List<ArgumentDecl>
        {
            new() { SwiftTypeSpec = new NamedTypeSpec(returnType), Name = string.Empty, PrivateName = string.Empty,
                    IsInOut = false, IsGeneric = false, ParentDecl = null, ModuleDecl = moduleDecl }
        };
        foreach (var parameterType in parameterTypes)
            signature.Add(new() { SwiftTypeSpec = new NamedTypeSpec(parameterType), Name = "_", PrivateName = "value",
                                  IsInOut = false, IsGeneric = false, ParentDecl = null, ModuleDecl = moduleDecl });
        return new MethodDecl
        {
            Name = name,
            MangledName = $"$s10TestModule5LevelO{name.Length}{name}yF",
            MethodType = methodType,
            IsConstructor = false,
            CSSignature = signature,
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = enumDecl,
            ModuleDecl = moduleDecl,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false
        };
    }

    [Theory]
    // A Swift enum with its own toRawValue() / fromRawValue(_:) keeps them; the generated helpers step aside.
    [InlineData(true, false, "ToSwiftRawValue", "FromRawValue")]
    [InlineData(false, true, "ToRawValue", "FromSwiftRawValue")]
    [InlineData(true, true, "ToSwiftRawValue", "FromSwiftRawValue")]
    [InlineData(false, false, "ToRawValue", "FromRawValue")]
    public void Emit_StringRawValueEnum_WithItsOwnRawValueMembers_HelpersTakeNamesThatDoNotCollide(
        bool ownTo, bool ownFrom, string expectedTo, string expectedFrom)
    {
        var typeDatabase = CreateTypeDatabaseWithString();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Level", moduleDecl, isFrozen: true);
        enumDecl.RawValueTypeName = "String";
        enumDecl.Cases.Add(CreateCase("low"));
        enumDecl.Cases.Add(CreateCase("high"));
        enumDecl.Methods.Add(CreateStringRawValueInitializer(enumDecl, moduleDecl));
        if (ownTo)
            enumDecl.Methods.Add(CreateEnumMethod("toRawValue", enumDecl, moduleDecl, "Swift.String", MethodType.Instance));
        if (ownFrom)
            enumDecl.Methods.Add(CreateEnumMethod("fromRawValue", enumDecl, moduleDecl, "Swift.Optional<TestModule.Level>", MethodType.Static, "Swift.String"));

        Assert.Equal((expectedTo, expectedFrom), EnumHandler.GetRawValueHelperNames(enumDecl));

        var (cs, _) = EmitEnum(enumDecl, typeDatabase);
        Assert.Contains($"public static unsafe string {expectedTo}(this Level value)", cs);
        Assert.Contains($"public static unsafe Level? {expectedFrom}(string rawValue)", cs);
        AssertEmittedCSharpParses(cs);
    }

    [Theory]
    // A non-frozen String enum projects to a class whose static FromRawValue sits beside the enum's
    // own static fromRawValue(_:); the class's factory takes the other name.
    [InlineData(true, "FromSwiftRawValue")]
    [InlineData(false, "FromRawValue")]
    public void Emit_ClassProjectedStringRawValueEnum_WithItsOwnFromRawValue_FactoryTakesANameThatDoesNotCollide(
        bool ownFrom, string expectedFrom)
    {
        var typeDatabase = CreateXCFrameworkTypeDatabaseWithString();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Level", moduleDecl, isFrozen: false);
        enumDecl.RawValueTypeName = "String";
        enumDecl.Cases.Add(CreateCase("low"));
        enumDecl.Cases.Add(CreateCase("high"));
        enumDecl.Methods.Add(CreateStringRawValueInitializer(enumDecl, moduleDecl));
        // The helper's name turns on the member's name and parameters alone; a String result keeps the
        // fixture inside what this harness's type database can project.
        if (ownFrom)
            enumDecl.Methods.Add(CreateEnumMethod("fromRawValue", enumDecl, moduleDecl, "Swift.String", MethodType.Static, "Swift.String"));

        var (cs, _) = EmitEnum(enumDecl, typeDatabase);
        Assert.Contains($"public static unsafe Level? {expectedFrom}(string rawValue)", cs);
        if (ownFrom)
            Assert.DoesNotContain("Level? FromRawValue(string rawValue)", cs);
        AssertEmittedCSharpParses(cs);
    }

    [Theory]
    // Only an enum that can hold a case the binding does not name documents what it becomes.
    [InlineData(false, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    public void Emit_CaseIdentityEnum_DocumentsWhatAnUnknownCaseBecomes(bool frozen, bool spiCase, bool expected)
    {
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Mode", moduleDecl, isFrozen: frozen);
        var hidden = CreateCase("hidden");
        hidden.IsSpiProtected = spiCase;
        if (spiCase)
            enumDecl.Cases.Add(hidden);
        enumDecl.Cases.Add(CreateCase("on"));
        enumDecl.Cases.Add(CreateCase("off"));

        var (cs, _) = EmitEnum(enumDecl, typeDatabase);
        var declaration = cs[..cs.IndexOf("public enum Mode", StringComparison.Ordinal)];
        Assert.Equal(expected, declaration.Contains("<c>Enum.IsDefined</c> is false for it", StringComparison.Ordinal));
        AssertEmittedCSharpParses(cs);
    }

    [Fact]
    public void GetRawValueHelperNames_FallsBackToTheEnumsNameWhenBothCandidatesAreTaken()
    {
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Level", moduleDecl, isFrozen: true);
        enumDecl.RawValueTypeName = "Int";
        enumDecl.Methods.Add(CreateEnumMethod("toRawValue", enumDecl, moduleDecl, "Swift.Int", MethodType.Instance));
        enumDecl.Methods.Add(CreateEnumMethod("toSwiftRawValue", enumDecl, moduleDecl, "Swift.Int", MethodType.Instance));

        Assert.Equal(("ToSwiftRawValueOfLevel", "FromRawValue"), EnumHandler.GetRawValueHelperNames(enumDecl));
    }

    [Fact]
    public void GetRawValueHelperNames_NeverReturnsANameTheEnumTakes()
    {
        // Every candidate taken, the enum-suffixed one included: the helper still gets a free name.
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Level", moduleDecl, isFrozen: true);
        enumDecl.RawValueTypeName = "Int";
        foreach (var name in new[] { "toRawValue", "toSwiftRawValue", "toSwiftRawValueOfLevel", "toSwiftRawValueOfLevelCase" })
            enumDecl.Methods.Add(CreateEnumMethod(name, enumDecl, moduleDecl, "Swift.Int", MethodType.Instance));

        Assert.Equal(("ToSwiftRawValueOfLevelCaseCase", "FromRawValue"), EnumHandler.GetRawValueHelperNames(enumDecl));
    }

    [Fact]
    public void Emit_FlooredSimpleEnum_ItsExtensionHelpersAdvertiseTheEnumsFloor()
    {
        var typeDatabase = CreateTypeDatabaseWithString();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Level", moduleDecl, isFrozen: true);
        enumDecl.RawValueTypeName = "String";
        enumDecl.AvailabilityAnnotations = new List<AvailabilityAnnotation> { new("iOS", "27.2", null, null, false, false, null, null) };
        enumDecl.Cases.Add(CreateCase("low"));
        var high = CreateCase("high");
        high.AvailabilityAnnotations = new List<AvailabilityAnnotation> { new("iOS", "28.0", null, null, false, false, null, null) };
        enumDecl.Cases.Add(high);
        enumDecl.Methods.Add(CreateStringRawValueInitializer(enumDecl, moduleDecl));
        enumDecl.Conformances.Add(new TypeConformance(
            enumDecl.SwiftTypeName, SwiftTypeName.FromModuleQualifiedName("Swift.CaseIterable"), ""));
        enumDecl.Properties.Add(new PropertyDecl
        {
            Name = "allCases",
            SwiftTypeSpec = new NamedTypeSpec("Swift.Array"),
            IsStatic = true,
            HasStorage = false,
            Accessors = Array.Empty<AccessorDecl>(),
            ParentDecl = enumDecl,
            ModuleDecl = moduleDecl
        });

        var (cs, swift) = EmitEnum(enumDecl, typeDatabase);

        foreach (var signature in new[]
                 {
                     "public static unsafe string ToRawValue(this Level value)",
                     "public static unsafe Level? FromRawValue(string rawValue)",
                     "public static global::System.Collections.Generic.IReadOnlyList<Level> AllCases",
                 })
            Assert.Contains("SupportedOSPlatform(\"ios27.2\")", EqualityFloorEmissionTests.AttributesBefore(cs, signature));
        // The helpers ask Swift, whose wrapper names the floored case only under #available (the
        // managed refusal before the call is the record's guard; RawStaged covers it at runtime).
        // The wrapper maps the constant through the enum's case helper, which names the floored case
        // only under #available.
        var toRawWrapper = swift[swift.IndexOf("SBW_TestModule_Level_ToRawValue", StringComparison.Ordinal)..];
        Assert.Contains("guard let __sbSelf = __sbCaseOf_TestModule_Level_", toRawWrapper[..toRawWrapper.IndexOf("__sbSelf.rawValue", StringComparison.Ordinal)]);
        Assert.Contains("if #available(iOS 28.0, *) { return .high as ", swift);
    }

    [Fact]
    public void Emit_SimpleEnumWithCaseIterable_EmitsAllCasesProperty()
    {
        // BX2: CaseIterable → pure C# AllCases property
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Status", moduleDecl, isFrozen: true);
        enumDecl.Cases.Add(CreateCase("active"));
        enumDecl.Cases.Add(CreateCase("inactive"));
        enumDecl.Conformances.Add(new TypeConformance(
            enumDecl.SwiftTypeName,
            SwiftTypeName.FromModuleQualifiedName("Swift.CaseIterable"),
            ""));
        // Add synthesized allCases property (filtered by IsSynthesizedProperty)
        enumDecl.Properties.Add(new PropertyDecl
        {
            Name = "allCases",
            SwiftTypeSpec = new NamedTypeSpec("Swift.Array"),
            IsStatic = true,
            HasStorage = false,
            Accessors = Array.Empty<AccessorDecl>(),
            ParentDecl = enumDecl,
            ModuleDecl = moduleDecl
        });

        var (csOutput, _) = EmitEnum(enumDecl, typeDatabase);

        Assert.Contains("public enum Status : int", csOutput);
        Assert.Contains("StatusExtensions", csOutput);
        Assert.Contains("AllCases", csOutput);
        Assert.Contains("Enum.GetValues<Status>()", csOutput);
    }

    [Fact]
    public void Emit_SimpleEnumWithMixedCompatibility_EmitsSomeSkipsSome()
    {
        // BX2: Compatible members emitted, incompatible skipped, enum still simple
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Status", moduleDecl, isFrozen: true);
        enumDecl.Cases.Add(CreateCase("active"));
        enumDecl.Cases.Add(CreateCase("inactive"));

        // Compatible: instance method returning same enum
        enumDecl.Methods.Add(new MethodDecl
        {
            Name = "next",
            MangledName = "$s10TestModule6StatusO4nextA2CyF",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                new() { SwiftTypeSpec = new NamedTypeSpec("TestModule.Status"), Name = "", PrivateName = "", IsInOut = false, IsGeneric = false, ParentDecl = null, ModuleDecl = moduleDecl }
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = enumDecl, ModuleDecl = moduleDecl, Throws = false, IsAsync = false, IsSynthesizedAccessor = false
        });

        // Incompatible: instance method with unsupported param
        enumDecl.Methods.Add(new MethodDecl
        {
            Name = "doComplex",
            MangledName = "$s10TestModule6StatusO9doComplexyyF",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                new() { SwiftTypeSpec = new TupleTypeSpec(new List<TypeSpec>()), Name = "", PrivateName = "", IsInOut = false, IsGeneric = false, ParentDecl = null, ModuleDecl = moduleDecl },
                new() { SwiftTypeSpec = new NamedTypeSpec("SomeModule.ComplexType"), Name = "arg", PrivateName = "arg", IsInOut = false, IsGeneric = false, ParentDecl = null, ModuleDecl = moduleDecl }
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = enumDecl, ModuleDecl = moduleDecl, Throws = false, IsAsync = false, IsSynthesizedAccessor = false
        });

        var (csOutput, _) = EmitEnum(enumDecl, typeDatabase);

        Assert.Contains("public enum Status : int", csOutput);
        Assert.Contains("Next(this Status self)", csOutput);   // compatible emitted
        Assert.DoesNotContain("DoComplex", csOutput);          // incompatible skipped
    }

    [Fact]
    public void Emit_StringRawValueEnumWithProperties_EmitsAsSimple()
    {
        // BX2: String enum with extra properties → C# enum (properties no longer block)
        var typeDatabase = CreateTypeDatabaseWithString();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("LogLevel", moduleDecl, isFrozen: true);
        enumDecl.RawValueTypeName = "String";
        enumDecl.Cases.Add(CreateCase("debug"));
        enumDecl.Cases.Add(CreateCase("info"));
        enumDecl.Methods.Add(CreateStringRawValueInitializer(enumDecl, moduleDecl));
        enumDecl.Properties.Add(CreateInstanceIntProperty("severity", enumDecl, moduleDecl));

        var (csOutput, _) = EmitEnum(enumDecl, typeDatabase);

        Assert.Contains("public enum LogLevel", csOutput);
        Assert.Contains("ToRawValue", csOutput);
        Assert.Contains("GetSeverity", csOutput);
        Assert.DoesNotContain(": ISwiftObject", csOutput);
    }

    [Fact]
    public void Emit_SimpleEnumWithSettableProperty_EmitsGetterOnly()
    {
        // BX2: Setter skipped, getter emitted
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Status", moduleDecl, isFrozen: true);
        enumDecl.Cases.Add(CreateCase("active"));
        enumDecl.Cases.Add(CreateCase("inactive"));
        // Property with both getter and setter
        enumDecl.Properties.Add(new PropertyDecl
        {
            Name = "priority",
            SwiftTypeSpec = new NamedTypeSpec("Swift.Int32"),
            IsStatic = false,
            HasStorage = false,
            Accessors = new List<AccessorDecl>
            {
                new GetAccessorDecl
                {
                    Method = new MethodDecl
                    {
                        Name = "priority_Get",
                        MangledName = "$s10TestModule6StatusO8priorityS2ivg",
                        MethodType = MethodType.Instance, IsConstructor = false,
                        CSSignature = new List<ArgumentDecl>
                        {
                            new() { SwiftTypeSpec = new NamedTypeSpec("Swift.Int32"), Name = "", PrivateName = "", IsInOut = false, IsGeneric = false, ParentDecl = null, ModuleDecl = moduleDecl }
                        },
                        GenericParameters = new List<GenericArgumentDecl>(),
                        ParentDecl = enumDecl, ModuleDecl = moduleDecl, Throws = false, IsAsync = false, IsSynthesizedAccessor = false
                    }
                },
                new SetAccessorDecl
                {
                    Method = new MethodDecl
                    {
                        Name = "priority_Set",
                        MangledName = "$s10TestModule6StatusO8priorityS2ivs",
                        MethodType = MethodType.Instance, IsConstructor = false,
                        CSSignature = new List<ArgumentDecl>(),
                        GenericParameters = new List<GenericArgumentDecl>(),
                        ParentDecl = enumDecl, ModuleDecl = moduleDecl, Throws = false, IsAsync = false, IsSynthesizedAccessor = false
                    }
                }
            },
            ParentDecl = enumDecl,
            ModuleDecl = moduleDecl
        });

        var (csOutput, _, report) = EmitReported(enumDecl, typeDatabase);

        Assert.Contains("public enum Status : int", csOutput);
        Assert.Contains("GetPriority(this Status self)", csOutput);
        // Setter should NOT be emitted as an extension method: an extension receives a copy of
        // the enum value, so the case the setter leaves would be lost. It is reported instead.
        Assert.DoesNotContain("SetPriority", csOutput);
        var row = Assert.Single(report!.SkippedItems, s => s.Name.Contains("priority", System.StringComparison.Ordinal));
        Assert.Equal(SkipReason.UnsupportedType, row.Reason);
        Assert.Contains("Setters on value-type enums", row.Details);
    }

    // ==================== ABI Correctness Tests ====================

    [Fact]
    public void Emit_InstanceMethodWithEnumParam_SwiftWrapperUsesScalarType()
    {
        // Issue #1: Instance method enum params must use scalar in Swift wrapper (matching C# P/Invoke),
        // not the enum type. The wrapper converts scalar → enum before calling the Swift method.
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Direction", moduleDecl, isFrozen: true);
        enumDecl.Cases.Add(CreateCase("north"));
        enumDecl.Cases.Add(CreateCase("south"));

        // Instance method: compare(other: Direction) -> Bool
        var compareMethod = new MethodDecl
        {
            Name = "compare",
            MangledName = "$s10TestModule9DirectionO7compareyS2bACF",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                new() { SwiftTypeSpec = new NamedTypeSpec("Swift.Bool"), Name = "", PrivateName = "", IsInOut = false, IsGeneric = false, ParentDecl = null, ModuleDecl = moduleDecl },
                new() { SwiftTypeSpec = new NamedTypeSpec("TestModule.Direction"), Name = "other", PrivateName = "other", IsInOut = false, IsGeneric = false, ParentDecl = null, ModuleDecl = moduleDecl }
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = enumDecl, ModuleDecl = moduleDecl, Throws = false, IsAsync = false, IsSynthesizedAccessor = false
        };
        enumDecl.Methods.Add(compareMethod);

        var (csOutput, swiftOutput) = EmitEnum(enumDecl, typeDatabase);

        // C# P/Invoke should use int for both tag and enum param
        Assert.Contains("int tag", csOutput);
        Assert.Contains("int other", csOutput);
        Assert.Contains(MarshallingHelpers.BoolPInvokeReturnAttribute, csOutput);

        // Swift wrapper param should be scalar (Int32), not Direction
        Assert.Contains("_ tag: Swift.Int32", swiftOutput);
        Assert.Contains("other: Swift.Int32", swiftOutput);
        // Swift wrapper should NOT declare param as Direction type
        Assert.DoesNotContain("other: Direction", swiftOutput);
    }

    [Fact]
    public void Emit_StaticMethodWithEnumParam_NonRawRepresentable_UsesTagSwitch()
    {
        // Issue #2: Non-RawRepresentable enum params must use tag switch, not rawValue init.
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Status", moduleDecl, isFrozen: true);
        // No RawValueTypeName — not RawRepresentable
        enumDecl.Cases.Add(CreateCase("active"));
        enumDecl.Cases.Add(CreateCase("inactive"));
        enumDecl.Methods.Add(CreateStaticMethodWithEnumParam("isValid", enumDecl, moduleDecl));

        var (_, swiftOutput) = EmitEnum(enumDecl, typeDatabase);

        // Should NOT use rawValue initializer (doesn't exist)
        Assert.DoesNotContain("rawValue:", swiftOutput);
        // Should use switch-based conversion
        Assert.Contains("switch value", swiftOutput);
        Assert.Contains("case 0: return .active as ", swiftOutput);
        Assert.Contains("case 1: return .inactive as ", swiftOutput);
    }

    [Fact]
    public void Emit_StaticMethodWithEnumParam_RawRepresentable_UsesTagSwitch()
    {
        // RawRepresentable enum params must also go through a switch (not an init(rawValue:)
        // call), so reconstruction works for any per-case scalar. This fixture sets no
        // explicit raw values, so the scalar is Swift's auto-increment; explicit-raw-value
        // param coverage lives in the Emit_IntRawValueEnum_* tests below.
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Status", moduleDecl, isFrozen: true);
        enumDecl.RawValueTypeName = "Int32";
        enumDecl.Cases.Add(CreateCase("active"));
        enumDecl.Cases.Add(CreateCase("inactive"));
        enumDecl.Methods.Add(CreateRawValueInitializer(enumDecl, moduleDecl));
        enumDecl.Methods.Add(CreateStaticMethodWithEnumParam("isValid", enumDecl, moduleDecl));

        var (_, swiftOutput) = EmitEnum(enumDecl, typeDatabase);

        // Should NOT use rawValue initializer (C# tags don't match Swift raw values); only the
        // FromRawValue helper, whose job is to run it, does.
        foreach (var wrapper in swiftOutput.Split("@_cdecl(").Skip(1).Where(w => !w.StartsWith("\"SBW_TestModule_Status_FromRawValue\"", StringComparison.Ordinal)))
            Assert.DoesNotContain("rawValue:", wrapper);
        // Should use switch-based conversion
        Assert.Contains("switch", swiftOutput);
    }

    [Fact]
    public void Emit_StringReturningMethodWithBoolParam_HasMarshalAsAttribute()
    {
        // Issue #3: String-return P/Invoke paths must include [MarshalAs(UnmanagedType.U1)] for bool params.
        var typeDatabase = CreateTypeDatabaseWithString();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Status", moduleDecl, isFrozen: true);
        enumDecl.RawValueTypeName = "Int32";
        enumDecl.Cases.Add(CreateCase("active"));
        enumDecl.Cases.Add(CreateCase("inactive"));
        enumDecl.Methods.Add(CreateRawValueInitializer(enumDecl, moduleDecl));

        // Static method: describe(verbose: Bool) -> String
        var describeMethod = new MethodDecl
        {
            Name = "describe",
            MangledName = "$s10TestModule6StatusO8describeyS2SbFZ",
            MethodType = MethodType.Static,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                new() { SwiftTypeSpec = new NamedTypeSpec("Swift.String"), Name = "", PrivateName = "", IsInOut = false, IsGeneric = false, ParentDecl = null, ModuleDecl = moduleDecl },
                new() { SwiftTypeSpec = new NamedTypeSpec("Swift.Bool"), Name = "verbose", PrivateName = "verbose", IsInOut = false, IsGeneric = false, ParentDecl = null, ModuleDecl = moduleDecl }
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = enumDecl, ModuleDecl = moduleDecl, Throws = false, IsAsync = false, IsSynthesizedAccessor = false
        };
        enumDecl.Methods.Add(describeMethod);

        var (csOutput, _) = EmitEnum(enumDecl, typeDatabase);

        // Bool param in P/Invoke must have MarshalAs attribute.
        //
        // Spelled out in full rather than compared against the emitter's own constant: the
        // qualification is the assertion. Generated code lands inside `namespace <SwiftModule>`,
        // so a bound library declaring a public `MarshalAs` or `UnmanagedType` would capture an
        // unqualified reference here. Comparing against the constant would track any respelling
        // of it, including one that drops the qualification.
        Assert.Contains(
            "[global::System.Runtime.InteropServices.MarshalAs(global::System.Runtime.InteropServices.UnmanagedType.U1)]",
            csOutput);
    }

    [Fact]
    public void Emit_StringReturningInstanceMethodWithEnumParam_CastsToUnderlyingType()
    {
        // Issue #3: String-return instance path must handle enum params correctly
        var typeDatabase = CreateTypeDatabaseWithString();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Direction", moduleDecl, isFrozen: true);
        enumDecl.RawValueTypeName = "Int32";
        enumDecl.Cases.Add(CreateCase("north"));
        enumDecl.Cases.Add(CreateCase("south"));
        enumDecl.Methods.Add(CreateRawValueInitializer(enumDecl, moduleDecl));

        // Instance method: describeRelativeTo(other: Direction) -> String
        var descMethod = new MethodDecl
        {
            Name = "describeRelativeTo",
            MangledName = "$s10TestModule9DirectionO17describeRelativeToySSSACF",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                new() { SwiftTypeSpec = new NamedTypeSpec("Swift.String"), Name = "", PrivateName = "", IsInOut = false, IsGeneric = false, ParentDecl = null, ModuleDecl = moduleDecl },
                new() { SwiftTypeSpec = new NamedTypeSpec("TestModule.Direction"), Name = "other", PrivateName = "other", IsInOut = false, IsGeneric = false, ParentDecl = null, ModuleDecl = moduleDecl }
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = enumDecl, ModuleDecl = moduleDecl, Throws = false, IsAsync = false, IsSynthesizedAccessor = false
        };
        enumDecl.Methods.Add(descMethod);

        var (csOutput, swiftOutput) = EmitEnum(enumDecl, typeDatabase);

        // C# P/Invoke should use int for enum param, not enum type
        Assert.Contains("int tag", csOutput);
        Assert.Contains("int other", csOutput);
        // C# call should cast enum to int
        Assert.Contains("(int)other", csOutput);

        // Swift wrapper should accept scalar, not enum type
        Assert.Contains("other: Swift.Int32", swiftOutput);
        Assert.DoesNotContain("other: Direction", swiftOutput);
    }

    private static PropertyDecl CreateInstanceStringProperty(string name, EnumDecl enumDecl, ModuleDecl moduleDecl)
    {
        return new PropertyDecl
        {
            Name = name,
            SwiftTypeSpec = new NamedTypeSpec("Swift.String"),
            IsStatic = false,
            HasStorage = false,
            Accessors = new List<AccessorDecl>
            {
                new GetAccessorDecl
                {
                    Method = new MethodDecl
                    {
                        Name = $"{name}_Get",
                        MangledName = $"$s10TestModule{enumDecl.Name.Length}{enumDecl.Name}O{name}SSvg",
                        MethodType = MethodType.Instance,
                        IsConstructor = false,
                        CSSignature = new List<ArgumentDecl>
                        {
                            new() { SwiftTypeSpec = new NamedTypeSpec("Swift.String"), Name = "", PrivateName = "", IsInOut = false, IsGeneric = false, ParentDecl = null, ModuleDecl = moduleDecl }
                        },
                        GenericParameters = new List<GenericArgumentDecl>(),
                        ParentDecl = enumDecl, ModuleDecl = moduleDecl, Throws = false, IsAsync = false, IsSynthesizedAccessor = false
                    }
                }
            },
            ParentDecl = enumDecl,
            ModuleDecl = moduleDecl
        };
    }

    private static PropertyDecl CreateInstanceOptionalStringProperty(string name, EnumDecl enumDecl, ModuleDecl moduleDecl)
    {
        var optStringSpec = new NamedTypeSpec("Swift.Optional", new NamedTypeSpec("Swift.String"));
        return new PropertyDecl
        {
            Name = name,
            SwiftTypeSpec = optStringSpec,
            IsStatic = false,
            HasStorage = false,
            Accessors = new List<AccessorDecl>
            {
                new GetAccessorDecl
                {
                    Method = new MethodDecl
                    {
                        Name = $"{name}_Get",
                        MangledName = $"$s10TestModule{enumDecl.Name.Length}{enumDecl.Name}O{name}SSSgvg",
                        MethodType = MethodType.Instance,
                        IsConstructor = false,
                        CSSignature = new List<ArgumentDecl>
                        {
                            new() { SwiftTypeSpec = optStringSpec, Name = "", PrivateName = "", IsInOut = false, IsGeneric = false, ParentDecl = null, ModuleDecl = moduleDecl }
                        },
                        GenericParameters = new List<GenericArgumentDecl>(),
                        ParentDecl = enumDecl, ModuleDecl = moduleDecl, Throws = false, IsAsync = false, IsSynthesizedAccessor = false
                    }
                }
            },
            ParentDecl = enumDecl,
            ModuleDecl = moduleDecl
        };
    }

    private static MethodDecl CreateStaticMethodWithEnumParam(string name, EnumDecl enumDecl, ModuleDecl moduleDecl)
    {
        return new MethodDecl
        {
            Name = name,
            MangledName = $"$s10TestModule{enumDecl.Name.Length}{enumDecl.Name}O{name}ySbACFZ",
            MethodType = MethodType.Static,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                new() { SwiftTypeSpec = new NamedTypeSpec("Swift.Bool"), Name = "", PrivateName = "", IsInOut = false, IsGeneric = false, ParentDecl = null, ModuleDecl = moduleDecl },
                new() { SwiftTypeSpec = new NamedTypeSpec($"TestModule.{enumDecl.Name}"), Name = "value", PrivateName = "value", IsInOut = false, IsGeneric = false, ParentDecl = null, ModuleDecl = moduleDecl }
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = enumDecl,
            ModuleDecl = moduleDecl,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false
        };
    }

    /// <summary>
    /// A simple enum's own members (instance and static, each with a String and a non-String
    /// result) take a String parameter. A <c>@_cdecl</c> function cannot take a Swift
    /// <c>String</c>, so the parameter crosses as its UTF-8 bytes and their count: a byte pointer and
    /// an <c>nint</c> on the P/Invoke, an optional byte pointer and an <c>Int</c> on the wrapper,
    /// which decodes them back into the String the member is called with.
    /// </summary>
    [Theory]
    [InlineData(MethodType.Instance, "Swift.String", "Label(this Mode self, string text)")]
    [InlineData(MethodType.Instance, "Swift.Bool", "Matches(this Mode self, string text)")]
    [InlineData(MethodType.Static, "Swift.String", "string Label(string text)")]
    [InlineData(MethodType.Static, "TestModule.Mode", "Mode Matches(string text)")]
    public void Emit_SimpleEnumMember_StringParameter_CrossesAsUtf8Bytes(MethodType methodType, string returnType, string signature)
    {
        var typeDatabase = CreateTypeDatabaseWithString();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Mode", moduleDecl, isFrozen: true);
        enumDecl.Cases.Add(CreateCase("on"));
        enumDecl.Cases.Add(CreateCase("off"));
        var name = returnType == "Swift.String" ? "label" : "matches";
        enumDecl.Methods.Add(new MethodDecl
        {
            Name = name,
            MangledName = $"$s10TestModule4ModeO{name.Length}{name}ySSF" + (methodType == MethodType.Static ? "Z" : ""),
            MethodType = methodType,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                new() { SwiftTypeSpec = new NamedTypeSpec(returnType), Name = "", PrivateName = "", IsInOut = false, IsGeneric = false, ParentDecl = null, ModuleDecl = moduleDecl },
                new() { SwiftTypeSpec = new NamedTypeSpec("Swift.String"), Name = "text", PrivateName = "text", IsInOut = false, IsGeneric = false, ParentDecl = null, ModuleDecl = moduleDecl },
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = enumDecl,
            ModuleDecl = moduleDecl,
            Throws = false,
            IsAsync = false,
        });

        var (csOutput, swiftOutput) = EmitEnum(enumDecl, typeDatabase);

        Assert.Contains(signature, csOutput);
        var cdecl = Regex.Match(swiftOutput, @"@_cdecl\(""SBW_TestModule_Mode_" + name + @"_[^""]+""\)\s*\n\s*public func [^(]+\((?<params>[^)]*)\)");
        Assert.True(cdecl.Success, swiftOutput);
        Assert.DoesNotContain("Swift.String", cdecl.Groups["params"].Value);
        Assert.Contains("_ textUtf8Ptr: Swift.UnsafePointer<Swift.UInt8>?, _ textUtf8Len: Swift.Int", cdecl.Groups["params"].Value);
        Assert.Contains("text: Swift.String(decoding: Swift.UnsafeBufferPointer(start: textUtf8Ptr, count: textUtf8Len), as: Swift.UTF8.self)", swiftOutput);

        var pinvoke = Regex.Match(csOutput, @"partial \S+ PInvoke_\w+\((?<params>[^)]*)\);");
        Assert.True(pinvoke.Success, csOutput);
        Assert.DoesNotContain("string", pinvoke.Groups["params"].Value);
        Assert.Contains("byte* textUtf8Ptr, nint textUtf8Len", pinvoke.Groups["params"].Value);
        Assert.DoesNotContain("StringMarshalling", csOutput);
        Assert.Contains("Encoding.UTF8.GetBytes(text)", csOutput);
        Assert.Contains("fixed (byte* __textUtf8Ptr = __textUtf8)", csOutput);
        Assert.Empty(CSharpSyntaxTree.ParseText(csOutput).GetDiagnostics());
    }

    /// <summary>
    /// A mutating member of an enum with cases runs on a variable holding the case; the case it
    /// leaves crosses back through a second slot (on a return or a throw, as Swift keeps a mutation
    /// made before a throw), and the C# extension takes its receiver by reference and stores it there.
    /// </summary>
    [Theory]
    [InlineData("Swift.Bool", false, false, "bool Toggle(this ref Mode self)")]
    [InlineData("TestModule.Mode", false, true, "Mode Toggle(this ref Mode self)")]
    [InlineData("Swift.Void", true, false, "void Toggle(this ref Mode self)")]
    [InlineData("Swift.String", false, true, "string Toggle(this ref Mode self)")]
    public void Emit_SimpleEnumMutatingMember_WritesTheCaseItLeftBackToTheReceiver(
        string returnType, bool throws, bool frozen, string signature)
    {
        var typeDatabase = CreateTypeDatabaseWithString();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Mode", moduleDecl, isFrozen: frozen);
        enumDecl.Cases.Add(CreateCase("on"));
        enumDecl.Cases.Add(CreateCase("off"));
        enumDecl.Methods.Add(new MethodDecl
        {
            Name = "toggle",
            MangledName = "$s10TestModule4ModeO6toggleyyF",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            IsMutating = true,
            CSSignature = new List<ArgumentDecl>
            {
                new() { SwiftTypeSpec = returnType == "Swift.Void" ? new TupleTypeSpec(new List<TypeSpec>()) : new NamedTypeSpec(returnType), Name = "", PrivateName = "", IsInOut = false, IsGeneric = false, ParentDecl = null, ModuleDecl = moduleDecl },
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = enumDecl,
            ModuleDecl = moduleDecl,
            Throws = throws,
            IsAsync = false,
        });

        var (csOutput, swiftOutput) = EmitEnum(enumDecl, typeDatabase);

        Assert.Empty(CSharpSyntaxTree.ParseText(csOutput).GetDiagnostics());
        var extensions = Assert.Single(CSharpSyntaxTree.ParseText(csOutput).GetRoot().DescendantNodes()
            .OfType<ClassDeclarationSyntax>(), type => type.Identifier.ValueText == "ModeExtensions");
        var member = GetExtensionMethod(extensions, "Toggle");
        Assert.Contains(signature, member);
        // The write-back precedes the error check and the return, so it holds on both exits.
        var writeBack = member.IndexOf("self = (Mode)", System.StringComparison.Ordinal);
        Assert.True(writeBack > 0, member);
        Assert.True(member.IndexOf("PInvoke_Toggle(", System.StringComparison.Ordinal) < writeBack, member);
        if (throws)
            Assert.True(writeBack < member.IndexOf("__error != ", System.StringComparison.Ordinal), member);
        var returnAt = member.IndexOf("return ", System.StringComparison.Ordinal);
        if (returnAt >= 0)
            Assert.True(writeBack < returnAt, member);
        Assert.Matches(@"partial \S+ PInvoke_Toggle\(int tag, out int selfOut", csOutput);

        var wrapper = GetSwiftWrapper(swiftOutput, "_sbw_Mode_toggle");
        Assert.Contains("_ tag: Swift.Int32, _ __sbSelfOut: Swift.UnsafeMutablePointer<Swift.Int32>", wrapper);
        // The write-back and the call read the case the wrapper bound, under the reserved local name.
        Assert.Matches($@"(guard )?var {Regex.Escape(EnumHandler.SwiftCaseLocal)}\b", wrapper);
        Assert.Contains($"defer {{ __sbSelfOut.pointee = __sbSelfOutTag({EnumHandler.SwiftCaseLocal}) }}", wrapper);
        Assert.Contains($"{EnumHandler.SwiftCaseLocal}.toggle()", wrapper);
    }

    [Fact]
    public void Emit_SimpleEnumNonMutatingMember_KeepsAByValueReceiver()
    {
        var typeDatabase = CreateTypeDatabaseWithString();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Mode", moduleDecl, isFrozen: false);
        enumDecl.Cases.Add(CreateCase("on"));
        enumDecl.Cases.Add(CreateCase("off"));
        enumDecl.Methods.Add(new MethodDecl
        {
            Name = "flag",
            MangledName = "$s10TestModule4ModeO4flagSbyF",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                new() { SwiftTypeSpec = new NamedTypeSpec("Swift.Bool"), Name = "", PrivateName = "", IsInOut = false, IsGeneric = false, ParentDecl = null, ModuleDecl = moduleDecl },
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = enumDecl,
            ModuleDecl = moduleDecl,
            Throws = false,
            IsAsync = false,
        });

        var (csOutput, swiftOutput) = EmitEnum(enumDecl, typeDatabase);

        Assert.Contains("Flag(this Mode self)", csOutput);
        Assert.DoesNotContain("selfOut", csOutput);
        Assert.DoesNotContain("__sbSelfOut", swiftOutput);
        Assert.Contains($"let {EnumHandler.SwiftCaseLocal}", GetSwiftWrapper(swiftOutput, "_sbw_Mode_flag"));
    }

    #region @_cdecl Enum Case Factory ABI Tests

    [Fact]
    public void Emit_CdeclEnumCaseWithString_UsesUtf8PtrLen()
    {
        // @_cdecl enum case factory with string associated value must use UTF-8 pointer + length
        // in P/Invoke (NativeAOT-safe), not SwiftString.Buffer (struct marshalling fails on NativeAOT)
        var typeDatabase = CreateTypeDatabaseWithString();
        typeDatabase.AsyncLibraryName = "TestModuleSwiftBindings";
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Message", moduleDecl, isFrozen: false);

        var textCase = CreateCase("text");
        textCase.AssociatedValues.Add(new NamedTypeSpec("Swift.String"));
        enumDecl.Cases.Add(textCase);
        enumDecl.Cases.Add(CreateCase("none"));

        var (csOutput, swiftOutput) = EmitEnum(enumDecl, typeDatabase);

        // C# P/Invoke should use IntPtr + int (UTF-8 pointer + length)
        Assert.Contains("IntPtr valueUtf8Ptr", csOutput);
        Assert.Contains("int valueUtf8Len", csOutput);
        Assert.DoesNotContain("Swift.SwiftString.Buffer", csOutput);
        // C# body should encode to UTF-8 bytes
        Assert.Contains("Encoding.UTF8.GetBytes", csOutput);
        // C# body should use fixed block for pinning
        Assert.Contains("fixed (byte*", csOutput);
        // Swift side should use UTF-8 reconstruction
        Assert.Contains("Utf8Ptr: Swift.UnsafePointer<Swift.UInt8>", swiftOutput);
        Assert.Contains("Utf8Len: Swift.Int", swiftOutput);
        Assert.Contains("Swift.UnsafeBufferPointer", swiftOutput);
    }

    [Fact]
    public void Emit_CdeclEnumCaseWithExistential_UsesIntPtrContainer()
    {
        // @_cdecl enum case factory with existential associated value must use
        // IntPtr in P/Invoke (pointer to pinned container), NOT by-value or ref
        var typeDatabase = CreateTypeDatabaseWithProtocol();
        typeDatabase.AsyncLibraryName = "TestModuleSwiftBindings";
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Event", moduleDecl, isFrozen: false);

        var failedCase = CreateCase("failed");
        failedCase.AssociatedValues.Add(new ProtocolListTypeSpec(new[] { new NamedTypeSpec("TestModule.ImageProcessing") }));
        enumDecl.Cases.Add(failedCase);
        enumDecl.Cases.Add(CreateCase("none"));

        var (csOutput, _) = EmitEnum(enumDecl, typeDatabase);

        // C# P/Invoke should use IntPtr (pointer to heap-allocated container)
        Assert.Contains("IntPtr value", csOutput);
        // C# body should extract container and heap-allocate for NativeAOT safety
        Assert.Contains("Container", csOutput);
        Assert.Contains("NativeMemory.Alloc", csOutput);
        Assert.Contains("Unsafe.Copy", csOutput);
        // The heap container is cleaned up via DestroyAndFreeExistential, which runs the existential
        // value-witness destroy (only when the owns-bit says a value was boxed at +1) and then frees
        // the heap. This replaced the unconditional inline NativeMemory.Free, which leaked the boxed
        // payload (swift_allocBox) for value conformers.
        Assert.Contains("DestroyAndFreeExistential", csOutput);
        // The owns-bit must be threaded out of GetOrCreate so the finally can decide whether to destroy.
        Assert.Contains("Owns", csOutput);
    }

    [Fact]
    public void Emit_CdeclEnumCaseWithPrimitive_UsesTheWrapperLibraryAndCallingConvention()
    {
        // @_cdecl enum case factory with primitive value should use CallConvCdecl
        var typeDatabase = CreateTypeDatabase();
        typeDatabase.AsyncLibraryName = "TestModuleSwiftBindings";
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Status", moduleDecl, isFrozen: false);

        var activeCase = CreateCase("active");
        activeCase.AssociatedValues.Add(new NamedTypeSpec("Swift.Int"));
        enumDecl.Cases.Add(activeCase);
        enumDecl.Cases.Add(CreateCase("none"));

        var (csOutput, swiftOutput) = EmitEnum(enumDecl, typeDatabase);

        // C# should use CallConvCdecl, not CallConvSwift
        PInvokeConventionAssert.CConvention(csOutput, "SBW_");
        // P/Invoke should NOT have SwiftIndirectResult
        Assert.DoesNotContain("SwiftIndirectResult", csOutput);
        // Should have IntPtr resultPtr as last param
        Assert.Contains("IntPtr resultPtr", csOutput);
        // Swift wrapper should have @_cdecl
        Assert.Contains("@_cdecl", swiftOutput);

        // The case factory P/Invoke must use the wrapper library
        Assert.Contains("LibraryImport(\"TestModuleSwiftBindings\", EntryPoint = \"SBW_TestModule_Status_active_", csOutput);
        // Must NOT use the original module library for SBW_ symbols
        Assert.DoesNotContain("LibraryImport(\"/tmp/TestModule.dylib\", EntryPoint = \"SBW_", csOutput);
    }

    [Fact]
    public void Emit_CdeclEnumCaseWithTuple_UsesPointerTransport()
    {
        // @_cdecl enum case factory with tuple associated value must use IntPtr
        // (pointer to tuple memory) in P/Invoke, NOT the by-value tuple type.
        // Swift wrapper receives UnsafeRawPointer and does .load(as: TupleType.self).
        var typeDatabase = CreateTypeDatabase();
        typeDatabase.AsyncLibraryName = "TestModuleSwiftBindings";
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Coordinate", moduleDecl, isFrozen: false);

        var pointCase = CreateCase("point");
        pointCase.AssociatedValues.Add(new TupleTypeSpec(new List<TypeSpec>
        {
            new NamedTypeSpec("Swift.Int"),
            new NamedTypeSpec("Swift.Bool")
        }));
        enumDecl.Cases.Add(pointCase);
        enumDecl.Cases.Add(CreateCase("none"));

        var (csOutput, swiftOutput) = EmitEnum(enumDecl, typeDatabase);

        // C# P/Invoke should use IntPtr for tuple (pointer transport), not ValueTuple
        Assert.Contains("IntPtr value, IntPtr resultPtr", csOutput);
        Assert.DoesNotContain("ValueTuple<long, bool> value", csOutput);
        // C# body should store tuple in a local and take its address
        Assert.Contains("Tuple = value;", csOutput);
        Assert.Contains("(&valueTuple)", csOutput);
        // Should use CallConvCdecl
        PInvokeConventionAssert.CConvention(csOutput, "SBW_");
        // Swift side should receive UnsafeRawPointer and load tuple
        Assert.Contains("UnsafeRawPointer", swiftOutput);
        Assert.Contains(".assumingMemoryBound(to:", swiftOutput);
        Assert.Contains("@_cdecl", swiftOutput);
    }

    [Fact]
    public void Emit_CdeclEnumCaseWithProjectedTuple_UsesDirectPInvoke()
    {
        // Tuple with string element: C# IntPtr (8 bytes) vs Swift String (16 bytes).
        // Memory layouts don't match, so @_cdecl pointer transport would give Swift
        // the wrong data. The case factory uses direct P/Invoke (SwiftIndirectResult pattern).
        var typeDatabase = CreateTypeDatabaseWithString();
        typeDatabase.AsyncLibraryName = "TestModuleSwiftBindings";
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Message", moduleDecl, isFrozen: false);

        var taggedCase = CreateCase("tagged");
        taggedCase.AssociatedValues.Add(new TupleTypeSpec(new List<TypeSpec>
        {
            new NamedTypeSpec("Swift.String"),
            new NamedTypeSpec("Swift.Int")
        }));
        enumDecl.Cases.Add(taggedCase);
        enumDecl.Cases.Add(CreateCase("none"));

        var (csOutput, swiftOutput) = EmitEnum(enumDecl, typeDatabase);

        // The Tagged case factory uses CallConvCdecl (SwiftIndirectResult pattern)
        Assert.Contains("SwiftIndirectResult", csOutput);
        PInvokeConventionAssert.AnyCConvention(csOutput);
        // No @_cdecl case factory wrapper should be emitted on the Swift side
        Assert.DoesNotContain("SBW_TestModule_Message_tagged", swiftOutput);
    }

    [Fact]
    public void Emit_CdeclEnumCaseWithExistentialTuple_DoesNotEmitCdeclWrapper()
    {
        // Tuple with existential element: ExistentialContainer layout may not match
        // Swift's tuple element layout. The @_cdecl gate rejects this, so no wrapper
        // is emitted. (The case factory may also be skipped by other type resolution gates.)
        var typeDatabase = CreateTypeDatabaseWithProtocol();
        typeDatabase.AsyncLibraryName = "TestModuleSwiftBindings";
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Event", moduleDecl, isFrozen: false);

        var failedCase = CreateCase("failed");
        failedCase.AssociatedValues.Add(new TupleTypeSpec(new List<TypeSpec>
        {
            new ProtocolListTypeSpec(new[] { new NamedTypeSpec("TestModule.ImageProcessing") }),
            new NamedTypeSpec("Swift.Int")
        }));
        enumDecl.Cases.Add(failedCase);
        enumDecl.Cases.Add(CreateCase("none"));

        var (_, swiftOutput) = EmitEnum(enumDecl, typeDatabase);

        // No @_cdecl case factory wrapper should be emitted for this case
        Assert.DoesNotContain("SBW_TestModule_Event_failed", swiftOutput);
        // The _sbw_case_ prefix is used for case factory @_cdecl wrappers
        Assert.DoesNotContain("_sbw_case_failed", swiftOutput);
    }

    [Fact]
    public void Emit_CdeclEnumCaseFactory_UnlabeledAssocValue_NoColonLabel()
    {
        // Regression test: unlabeled associated values must produce no argument label
        // in the Swift wrapper, not "(: value0)" which is invalid Swift syntax.
        var typeDatabase = CreateTypeDatabase();
        typeDatabase.AsyncLibraryName = "TestModuleSwiftBindings";
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Error", moduleDecl, isFrozen: false);

        var errorCase = CreateCase("statusCodeUnacceptable");
        // Unlabeled: TypeLabel is null
        errorCase.AssociatedValues.Add(new NamedTypeSpec("Swift.Int") { TypeLabel = null });
        enumDecl.Cases.Add(errorCase);
        enumDecl.Cases.Add(CreateCase("none"));

        var (_, swiftOutput) = EmitEnum(enumDecl, typeDatabase);

        // Must NOT contain "(: " — that's the bug pattern from unlabeled values
        Assert.DoesNotContain("(: ", swiftOutput);
        // Must contain the correct unlabeled construction
        Assert.Contains("statusCodeUnacceptable(value0)", swiftOutput);
    }

    [Fact]
    public void Emit_XcframeworkEnum_MetadataFallback_EmitsTryCatchWithDylibFallback()
    {
        // Regression test: when the wrapper DLL is unavailable (e.g., wrapper compilation
        // failed for a sub-module), GetTypeMetadata() must fall back to the dylib's
        // CallConvSwift metadata accessor instead of throwing TypeInitializationException.
        var typeDatabase = CreateTypeDatabase();
        typeDatabase.AsyncLibraryName = "TestModuleSwiftBindings";
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("CardScanSheetResult", moduleDecl, isFrozen: false);

        var completedCase = CreateCase("completed");
        completedCase.AssociatedValues.Add(new NamedTypeSpec("Swift.Int"));
        enumDecl.Cases.Add(completedCase);
        enumDecl.Cases.Add(CreateCase("cancelled"));

        var (csOutput, _) = EmitEnum(enumDecl, typeDatabase);

        // Must have try/catch fallback pattern
        Assert.Contains("try", csOutput);
        Assert.Contains("return PInvoke_getMetadata();", csOutput);
        // Pinned to the qualified spelling: this catch lands inside `namespace <SwiftModule>`,
        // so a bare `System.` root would be captured by a Swift type projected as `System`.
        Assert.Contains("catch (global::System.DllNotFoundException)", csOutput);
        Assert.Contains("catch (global::System.EntryPointNotFoundException)", csOutput);
        Assert.Contains("return PInvoke_getMetadata_fallback();", csOutput);

        // Primary P/Invoke targets wrapper DLL with Cdecl calling convention
        Assert.Contains("LibraryImport(\"TestModuleSwiftBindings\"", csOutput);
        Assert.Contains("PInvoke_getMetadata", csOutput);

        // Fallback P/Invoke targets the original dylib
        Assert.Contains("PInvoke_getMetadata_fallback", csOutput);
        Assert.Contains("LibraryImport(\"/tmp/TestModule.dylib\"", csOutput);
    }

    private static TypeDatabase CreateTypeDatabaseWithProtocol()
    {
        var typeDatabase = CreateTypeDatabaseWithString();

        var testModule = new ModuleTypeDatabase("TestModule_protocols", "/tmp/TestModule.dylib");
        testModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("TestModule.ImageProcessing"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", "IImageProcessing"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.ImageProcessing"),
                MetadataAccessor = "$s10TestModule15ImageProcessingMp",
                Flags = TypeRecordFlags.None,
                Kind = TypeRecordKind.Protocol
            });
        typeDatabase.AddModuleDatabase(testModule);

        return typeDatabase;
    }

    #endregion

    #region Keyword Label Tests (S1 — verbatim prefix in compound names)

    [Fact]
    public void Emit_EnumCaseWithKeywordLabel_StringParam_UsesValidCompoundNames()
    {
        // S1 bug: enum case with keyword label "in" → SanitizeParameterName returns "@in"
        // Compound variable names were emitted as "__@in" (invalid) instead of "__in" (valid).
        var typeDatabase = CreateTypeDatabaseWithString();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("FilterScope", moduleDecl, isFrozen: false);

        var includeCase = CreateCase("include");
        var stringType = new NamedTypeSpec("Swift.String") { TypeLabel = "in" };
        includeCase.AssociatedValues.Add(stringType);
        enumDecl.Cases.Add(includeCase);

        var (csOutput, _) = EmitEnum(enumDecl, typeDatabase);

        // Method signature should use @in (valid verbatim identifier)
        Assert.Contains("string @in", csOutput);
        // Compound variable name must NOT contain __@in (@ after other chars is invalid)
        Assert.DoesNotContain("__@in", csOutput);
        // Compound variable name should use __in (stripped prefix)
        Assert.Contains("__in", csOutput);
        Assert.Contains("new SwiftString(@in)", csOutput);
    }

    [Fact]
    public void Emit_EnumCaseWithKeywordLabel_IntParam_UsesValidCompoundNames()
    {
        // Same S1 bug with non-string keyword label — no compound variable needed,
        // but verify the parameter name in the signature is correct (@for).
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("FilterScope", moduleDecl, isFrozen: false);

        var excludeCase = CreateCase("exclude");
        var intType = new NamedTypeSpec("Swift.Int") { TypeLabel = "for" };
        excludeCase.AssociatedValues.Add(intType);
        enumDecl.Cases.Add(excludeCase);

        var (csOutput, _) = EmitEnum(enumDecl, typeDatabase);

        // Parameter in method signature should be escaped: long @for
        Assert.Contains("@for", csOutput);
        // No compound variable names should have __@for
        Assert.DoesNotContain("__@for", csOutput);
    }

    [Fact]
    public void Emit_EnumCaseWithMultipleKeywordLabels_UsesValidCompoundNames()
    {
        // Multiple keyword-labeled associated values (matches FilterScope.swift fixture)
        var typeDatabase = CreateTypeDatabaseWithString();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("FilterScope", moduleDecl, isFrozen: false);

        var customCase = CreateCase("custom");
        var operatorType = new NamedTypeSpec("Swift.String") { TypeLabel = "operator" };
        var classType = new NamedTypeSpec("Swift.String") { TypeLabel = "class" };
        customCase.AssociatedValues.Add(operatorType);
        customCase.AssociatedValues.Add(classType);
        enumDecl.Cases.Add(customCase);

        var (csOutput, _) = EmitEnum(enumDecl, typeDatabase);

        // Both keyword params should use valid verbatim identifiers in the signature
        Assert.Contains("@operator", csOutput);
        Assert.Contains("@class", csOutput);
        // Neither should produce invalid compound names
        Assert.DoesNotContain("__@operator", csOutput);
        Assert.DoesNotContain("__@class", csOutput);
        // Valid compound names should be present
        Assert.Contains("__operator", csOutput);
        Assert.Contains("__class", csOutput);
    }

    // Read-back direction. The construction side (above) de-escapes before composing `__{name}`;
    // the marshalling side names its scratch temps `_{name}_raw` / `__{name}_meta` and used to
    // compose them straight onto the escaped spelling. Only a MULTI-payload case reaches it with a
    // label-derived name — a single payload marshals under the emitter's own `value` — so the
    // shapes here all carry a sibling.
    public static TheoryData<string, TypeSpec> KeywordLabelledPayloads => new()
    {
        // Bare `Any`: the zero-witness existential extraction, which mints `_{name}_raw` for the
        // container and `__{name}_meta` for the witness-table destroy.
        { "object", new ProtocolListTypeSpec() },
        // Marker-only composition, same container, different spelling of the same path.
        { "params", new ProtocolListTypeSpec(new[] { new NamedTypeSpec("Swift.Sendable") }) },
        // Container payload: the projection path mints `_{name}_raw` and converts out of it.
        { "base", new NamedTypeSpec("Swift.String") },
        // Plain scalar: no temp at all, so this one guards against the fix disturbing the
        // signature's own escaped spelling.
        { "event", new NamedTypeSpec("Swift.Int") },
    };

    [Theory]
    [MemberData(nameof(KeywordLabelledPayloads))]
    public void Emit_MultiPayloadCaseWithKeywordLabel_EmitsParseableCSharp(string keywordLabel, TypeSpec payload)
    {
        var typeDatabase = CreateTypeDatabaseWithString();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("LoadError", moduleDecl, isFrozen: true);

        var failedCase = CreateCase("failed");
        payload.TypeLabel = keywordLabel;
        failedCase.AssociatedValues.Add(payload);
        failedCase.AssociatedValues.Add(new NamedTypeSpec("Swift.String") { TypeLabel = "reason" });
        enumDecl.Cases.Add(failedCase);
        enumDecl.Cases.Add(CreateCase("none"));

        var (csOutput, _) = EmitEnum(enumDecl, typeDatabase);

        // The property the C# compiler cares about, asserted structurally rather than by naming a
        // spelling: `@` is only legal as an identifier's FIRST character, so an emitted file is
        // unparseable the moment one follows an identifier character. This used to be `_@object_raw`.
        AssertEmittedCSharpParses(csOutput);
    }

    [Theory]
    [MemberData(nameof(KeywordLabelledPayloads))]
    public void Emit_MultiPayloadCaseWithKeywordLabel_KeepsTheEscapedSpellingOnTheValueItself(
        string keywordLabel, TypeSpec payload)
    {
        // The other half of the contract: the de-escaping is for compound names only. The projected
        // payload is part of the public surface, so it must still be declared as `@object` — the
        // faithful Swift label — not silently renamed.
        var typeDatabase = CreateTypeDatabaseWithString();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("LoadError", moduleDecl, isFrozen: true);

        var failedCase = CreateCase("failed");
        payload.TypeLabel = keywordLabel;
        failedCase.AssociatedValues.Add(payload);
        failedCase.AssociatedValues.Add(new NamedTypeSpec("Swift.String") { TypeLabel = "reason" });
        enumDecl.Cases.Add(failedCase);
        enumDecl.Cases.Add(CreateCase("none"));

        var (csOutput, _) = EmitEnum(enumDecl, typeDatabase);

        Assert.Contains($"@{keywordLabel}", csOutput);
    }

    [Fact]
    public void Emit_MultiPayloadCaseWithOrdinaryLabel_IsUnchangedByTheDeEscaping()
    {
        // The control. Nothing is escaped, so the temps keep the spellings the corpus has always
        // carried — the fix is inert for every label that is not a keyword.
        var typeDatabase = CreateTypeDatabaseWithString();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("LoadError", moduleDecl, isFrozen: true);

        var failedCase = CreateCase("failed");
        failedCase.AssociatedValues.Add(new ProtocolListTypeSpec { TypeLabel = "payload" });
        failedCase.AssociatedValues.Add(new NamedTypeSpec("Swift.String") { TypeLabel = "reason" });
        enumDecl.Cases.Add(failedCase);
        enumDecl.Cases.Add(CreateCase("none"));

        var (csOutput, _) = EmitEnum(enumDecl, typeDatabase);

        AssertEmittedCSharpParses(csOutput);
        Assert.Contains("_payload_raw", csOutput);
        Assert.Contains("__payload_meta", csOutput);
    }

    /// <summary>
    /// Parses the emitted C# and fails on any syntax error. Parsing, not binding — the fixture's
    /// type database is a stub, so unresolved names are expected and irrelevant; what is being
    /// asserted is that the text is a well-formed compilation unit at all. An identifier carrying a
    /// verbatim <c>@</c> anywhere but its first character is exactly the shape that is not.
    /// </summary>
    private static void AssertEmittedCSharpParses(string csOutput)
    {
        var diagnostics = CSharpSyntaxTree.ParseText(csOutput)
            .GetDiagnostics()
            .Where(d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error)
            .Select(d => d.ToString())
            .ToList();

        Assert.Empty(diagnostics);
    }

    #endregion

    private static (string csOutput, string swiftOutput) EmitEnum(EnumDecl enumDecl, TypeDatabase typeDatabase)
    {
        var (csOutput, swiftOutput, _) = EmitEnumWithContext(enumDecl, typeDatabase);
        // The wrapper file as written carries the case-mapping helpers its sites call.
        return (csOutput, SimpleEnumCrossing.AppendHelperDefinitions(swiftOutput));
    }

    // Same as EmitEnum but also returns the ModuleEmissionContext, so a test can assert on
    // state the enum handler records for later module-initializer emission (e.g. the simple-enum
    // metadata registrations, which never land in the per-enum C# output).
    private static (string csOutput, string swiftOutput, ModuleEmissionContext emissionCtx) EmitEnumWithContext(
        EnumDecl enumDecl, TypeDatabase typeDatabase)
    {
        var csOutput = new StringWriter();
        var swiftOutput = new StringWriter();
        var csWriter = new CSharpWriter(csOutput);
        var swiftWriter = new SwiftWriter(swiftOutput);

        var handler = new EnumHandler(new NullLogger<EnumHandler>());
        var env = handler.Marshal(enumDecl, typeDatabase);
        var conductor = new Conductor(new NullLoggerFactory());
        var emissionCtx = new ModuleEmissionContext();
        var context = new TypeHandlerContext(null, new(), null, EmissionContext: emissionCtx);
        handler.Emit(csWriter, swiftWriter, env, conductor, context);

        return (csOutput.ToString(), swiftOutput.ToString(), emissionCtx);
    }

    [Fact]
    public void Emit_StringRawValueEnum_RawValueHelpersAskSwift()
    {
        // A non-@objc enum's interface prints no raw values, so ToRawValue/FromRawValue never
        // spell one in C#: they call wrappers running Swift's own .rawValue and init(rawValue:).
        var typeDatabase = CreateTypeDatabaseWithString();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("LogLevel", moduleDecl, isFrozen: true);
        enumDecl.RawValueTypeName = "String";
        var debugCase = CreateCase("debug");
        debugCase.RawValue = "[DEBUG]";
        var infoCase = CreateCase("info");
        infoCase.RawValue = "[INFO]";
        enumDecl.Cases.Add(debugCase);
        enumDecl.Cases.Add(infoCase);
        enumDecl.Methods.Add(CreateStringRawValueInitializer(enumDecl, moduleDecl));

        var (csOutput, swiftOutput) = EmitEnum(enumDecl, typeDatabase);

        Assert.Contains("public static unsafe string ToRawValue(this LogLevel value)", csOutput);
        Assert.Contains("public static unsafe LogLevel? FromRawValue(string rawValue)", csOutput);
        Assert.Contains("EntryPoint = \"SBW_TestModule_LogLevel_ToRawValue\"", csOutput);
        Assert.Contains("EntryPoint = \"SBW_TestModule_LogLevel_FromRawValue\"", csOutput);
        Assert.DoesNotContain("\"debug\"", csOutput);
        Assert.DoesNotContain("\"[DEBUG]\"", csOutput);
        Assert.Contains("@_cdecl(\"SBW_TestModule_LogLevel_ToRawValue\")", swiftOutput);
        Assert.Contains("var rawValue: Swift.String = __sbSelf.rawValue", swiftOutput);
        Assert.Contains("TestModule.LogLevel(rawValue: rawValue)", swiftOutput);
    }

    [Fact]
    public void Emit_MainActorStringRawValueEnum_FallsBackToCaseNames()
    {
        // A main-actor enum's helpers cannot run its members from a wrapper, so they stay pure C#
        // and use the case name where the interface prints no raw value (Swift's default for a
        // case declared without one).
        var typeDatabase = CreateTypeDatabaseWithString();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Status", moduleDecl, isFrozen: true);
        enumDecl.IsMainActorIsolated = true;
        enumDecl.RawValueTypeName = "String";
        enumDecl.Cases.Add(CreateCase("active"));  // No RawValue set
        enumDecl.Cases.Add(CreateCase("inactive")); // No RawValue set
        enumDecl.Methods.Add(CreateStringRawValueInitializer(enumDecl, moduleDecl));

        var (csOutput, _) = EmitEnum(enumDecl, typeDatabase);

        // Must fall back to case names
        Assert.Contains("\"active\"", csOutput);
        Assert.Contains("\"inactive\"", csOutput);
    }

    [Fact]
    public void Emit_IntRawValueEnum_ExplicitRawValues_EmittedAsScalarsNotOrdinals()
    {
        // An integral RawRepresentable enum with explicit Swift raw values (e.g. an
        // error-code enum declaring `case wrongPassword = 17009`) must surface the REAL raw
        // value in the emitted C# member AND in every @_cdecl marshalling switch — not the
        // declaration-order ordinal (0,1,2...). The four sites must agree by construction.
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("AuthErrorCode", moduleDecl, isFrozen: true);
        // Only an @objc enum's interface prints raw values (and its in-memory value is the raw value).
        enumDecl.IsObjC = true;
        enumDecl.RawValueTypeName = "Int";
        var wrongPassword = CreateCase("wrongPassword");
        wrongPassword.RawValue = "17009";
        var userNotFound = CreateCase("userNotFound");
        userNotFound.RawValue = "17011";
        enumDecl.Cases.Add(wrongPassword);
        enumDecl.Cases.Add(userNotFound);
        enumDecl.Methods.Add(CreateRawValueInitializer(enumDecl, moduleDecl));
        // A method returning the enum (enum->scalar) and one taking it (scalar->enum),
        // plus a property of the enum type (scalar->enum reconstruction).
        enumDecl.Methods.Add(CreateStaticMethod("current", enumDecl, moduleDecl));
        enumDecl.Methods.Add(CreateStaticMethodWithEnumParam("isFatal", enumDecl, moduleDecl));
        enumDecl.Properties.Add(CreateInstanceIntProperty("code", enumDecl, moduleDecl));

        var (csOutput, swiftOutput) = EmitEnum(enumDecl, typeDatabase);

        // C# enum member carries the real raw value, NOT the ordinal.
        Assert.Contains("WrongPassword = 17009,", csOutput);
        Assert.Contains("UserNotFound = 17011,", csOutput);
        Assert.DoesNotContain("WrongPassword = 0,", csOutput);
        Assert.DoesNotContain("UserNotFound = 1,", csOutput);
        // enum -> scalar (return path) uses the raw value.
        Assert.Contains("case .wrongPassword: return 17009", swiftOutput);
        Assert.Contains("case .userNotFound: return 17011", swiftOutput);
        // scalar -> enum (reconstruction / param) uses the raw value.
        Assert.Contains("case 17009: __sbSelf = .wrongPassword", swiftOutput);
        Assert.Contains("case 17011: __sbSelf = .userNotFound", swiftOutput);
        Assert.Contains("case 17009: return .wrongPassword", swiftOutput);
        Assert.Contains("case 17011: return .userNotFound", swiftOutput);
    }

    [Fact]
    public void Emit_NonObjCIntRawValueEnum_ExplicitRawValues_CrossAsCaseTags()
    {
        // A plain Swift `enum Shade: Int { case light = 1; case dark = 2 }` crosses as its case
        // tag: its interface prints no raw values, and its in-memory value is the declaration-order
        // index. The C# constants, the enum->scalar switch and the scalar->enum switch must all use
        // that index, never the raw value, or a member reaches Swift as the wrong case.
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Shade", moduleDecl, isFrozen: true);
        enumDecl.RawValueTypeName = "Int";
        var light = CreateCase("light");
        light.RawValue = "1";
        var dark = CreateCase("dark");
        dark.RawValue = "2";
        enumDecl.Cases.Add(light);
        enumDecl.Cases.Add(dark);
        enumDecl.Methods.Add(CreateRawValueInitializer(enumDecl, moduleDecl));
        enumDecl.Methods.Add(CreateStaticMethod("current", enumDecl, moduleDecl));
        enumDecl.Methods.Add(CreateStaticMethodWithEnumParam("isFatal", enumDecl, moduleDecl));
        enumDecl.Properties.Add(CreateInstanceIntProperty("code", enumDecl, moduleDecl));

        Assert.True(enumDecl.CrossesAsCaseTag);
        Assert.Equal(0, enumDecl.GetCaseMarshalScalar(light));
        Assert.Equal(1, enumDecl.GetCaseMarshalScalar(dark));

        var (csOutput, swiftOutput) = EmitEnum(enumDecl, typeDatabase);

        Assert.Contains("Light = 0,", csOutput);
        Assert.Contains("Dark = 1,", csOutput);
        Assert.DoesNotContain("Light = 1,", csOutput);
        Assert.DoesNotContain("Dark = 2,", csOutput);
        Assert.Contains("case .light: return 0", swiftOutput);
        Assert.Contains("case .dark: return 1", swiftOutput);
        Assert.Contains("case 0: return .light as ", swiftOutput);
        Assert.Contains("case 1: return .dark as ", swiftOutput);
        Assert.DoesNotContain("case .dark: return 2", swiftOutput);
        // The doc comment tells a consumer the members are indices, not raw values.
        Assert.Contains("declaration-order indices, not their Swift raw values", csOutput);
    }

    [Fact]
    public void Emit_NonObjCIntRawValueEnum_RawValueHelpersAskSwift()
    {
        // The raw value of a case-tag enum is only knowable from Swift, so ToRawValue and
        // FromRawValue go through wrapper entry points that call `.rawValue` and
        // `init(rawValue:)` on the real Swift type, rather than C# arithmetic on the constant.
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Shade", moduleDecl, isFrozen: true);
        enumDecl.RawValueTypeName = "Int";
        var light = CreateCase("light");
        light.RawValue = "1";
        var dark = CreateCase("dark");
        dark.RawValue = "2";
        enumDecl.Cases.Add(light);
        enumDecl.Cases.Add(dark);
        enumDecl.Methods.Add(CreateRawValueInitializer(enumDecl, moduleDecl));

        var (csOutput, swiftOutput) = EmitEnum(enumDecl, typeDatabase);

        Assert.Contains("@_cdecl(\"SBW_TestModule_Shade_ToRawValue\")", swiftOutput);
        Assert.Contains("@_cdecl(\"SBW_TestModule_Shade_FromRawValue\")", swiftOutput);
        Assert.Contains("return __sbSelf.rawValue", swiftOutput);
        Assert.Contains("TestModule.Shade(rawValue: rawValue)", swiftOutput);
        Assert.Contains("ToRawValue(this Shade value)", csOutput);
        Assert.Contains("Shade? FromRawValue(", csOutput);
        Assert.Contains("\"SBW_TestModule_Shade_ToRawValue\"", csOutput);
        Assert.Contains("\"SBW_TestModule_Shade_FromRawValue\"", csOutput);
    }

    [Fact]
    public void Emit_NonObjCIntRawValueEnum_ToRawValueRefusesAValueThatNamesNoCase()
    {
        // ToRawValue hands Swift any value: a published member, or a case the binding does not name
        // that Swift handed out. Swift reports a value that names no case through the found flag,
        // and C# refuses it there instead of the wrapper stopping the process.
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Shade", moduleDecl, isFrozen: true);
        enumDecl.RawValueTypeName = "Int";
        enumDecl.Cases.Add(CreateCase("light"));
        enumDecl.Cases.Add(CreateCase("dark"));
        enumDecl.Methods.Add(CreateRawValueInitializer(enumDecl, moduleDecl));

        var (csOutput, swiftOutput) = EmitEnum(enumDecl, typeDatabase);

        var toRaw = csOutput[csOutput.IndexOf("ToRawValue(this Shade value)", StringComparison.Ordinal)..];
        var call = toRaw.IndexOf("PInvoke_ToRawValue(tag, &found)", StringComparison.Ordinal);
        Assert.True(call > 0, toRaw);
        Assert.True(call < toRaw.IndexOf("if (found == 0)", StringComparison.Ordinal));
        Assert.True(toRaw.IndexOf("if (found == 0)", StringComparison.Ordinal) < toRaw.IndexOf("ArgumentOutOfRangeException", StringComparison.Ordinal));
        var swiftToRaw = swiftOutput[swiftOutput.IndexOf("@_cdecl(\"SBW_TestModule_Shade_ToRawValue\")", StringComparison.Ordinal)..];
        swiftToRaw = swiftToRaw[..swiftToRaw.IndexOf("@_cdecl(", 10, StringComparison.Ordinal)];
        Assert.Contains("else { found.pointee = 0; return 0 }", swiftToRaw);
        Assert.DoesNotContain("preconditionFailure", swiftToRaw);
    }

    [Fact]
    public void Emit_NonObjCIntRawValueEnum_SpiCase_HasNoMemberAndCrossesAsAnUnnamedValue()
    {
        // An @_spi case keeps its slot but has no C# member and no name the wrapper can spell. Its
        // slot index names no case on the way in; FromRawValue of its raw value finds it as Swift
        // does, and it reaches C# as its unnamed value through the enum's helper.
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Shade", moduleDecl, isFrozen: false);
        enumDecl.RawValueTypeName = "Int";
        enumDecl.Cases.Add(CreateCase("light"));
        var hidden = CreateCase("hidden");
        hidden.IsSpiProtected = true;
        enumDecl.Cases.Add(hidden);
        enumDecl.Cases.Add(CreateCase("dark"));
        enumDecl.Methods.Add(CreateRawValueInitializer(enumDecl, moduleDecl));

        var (csOutput, swiftOutput) = EmitEnum(enumDecl, typeDatabase);

        Assert.DoesNotContain("Hidden", csOutput);
        // Not @frozen: Dark's constant is keyed by its name, so the hidden case before it moves nothing.
        Assert.Matches($@"Dark\s*=\s*{EnumDecl.NameKeyedCaseId("dark")}", csOutput);
        var fromRaw = swiftOutput[swiftOutput.IndexOf("@_cdecl(\"SBW_TestModule_Shade_FromRawValue\")", StringComparison.Ordinal)..];
        Assert.Matches(@"return Swift\.Int64\(truncatingIfNeeded: __sbIndexOf_TestModule_Shade_[0-9A-F]+\(result\)\)", fromRaw);
        Assert.DoesNotContain(".hidden", fromRaw);
    }

    [Fact]
    public void Emit_MainActorIntRawValueEnum_RemarkPromisesNoHelpers()
    {
        // A main-actor enum gets no Swift-backed helpers, so its remark must not point at them.
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Shade", moduleDecl, isFrozen: true);
        enumDecl.RawValueTypeName = "Int";
        enumDecl.IsMainActorIsolated = true;
        enumDecl.Cases.Add(CreateCase("light"));
        enumDecl.Cases.Add(CreateCase("dark"));
        enumDecl.Methods.Add(CreateRawValueInitializer(enumDecl, moduleDecl));

        var (csOutput, swiftOutput) = EmitEnum(enumDecl, typeDatabase);

        Assert.Contains("declaration-order indices", csOutput);
        Assert.DoesNotContain("ToRawValue", csOutput);
        Assert.DoesNotContain("SBW_TestModule_Shade_ToRawValue", swiftOutput);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Emit_CharacterRawValueEnum_FromRawValueTakesTheStringItSpells(bool isFrozen)
    {
        // C# has no Character and a @_cdecl wrapper cannot take one: the raw value crosses as the
        // one-grapheme string it spells, and a string that is not one grapheme names no case
        // (Character(_:) would trap on it).
        var database = CreateXCFrameworkTypeDatabase();
        var module = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var declaration = CreateEnumDecl("Letter", module, isFrozen);
        declaration.RawValueTypeName = "Character";
        declaration.Cases.Add(CreateCase("ex"));
        declaration.Cases.Add(CreateCase("why"));
        declaration.Methods.Add(CreateTypedRawValueInitializer(declaration, module, "Swift.Character"));

        var (output, swift) = EmitEnum(declaration, database);

        Assert.Contains("Letter? FromRawValue(string rawValue)", output);
        Assert.DoesNotContain("Character rawValue", output);
        var wrapper = swift[swift.IndexOf("@_cdecl(\"SBW_TestModule_Letter_InitWithRawValue\")", StringComparison.Ordinal)..];
        Assert.Contains("_ slicePtr: Swift.UnsafeRawPointer", wrapper);
        Assert.DoesNotContain("Swift.Character)", wrapper[..wrapper.IndexOf('{')]);
        Assert.Contains("str.count == 1", wrapper);
        Assert.Contains("(rawValue: Swift.Character(str))", wrapper);
    }

    [Fact]
    public void Emit_ObjCIntRawValueEnum_HasNoSwiftRawValueHelpersOrIndexRemark()
    {
        // An @objc enum's constants already are its raw values, so it needs neither the
        // Swift-backed helpers nor the remark that the members are indices.
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Shade", moduleDecl, isFrozen: true);
        enumDecl.IsObjC = true;
        enumDecl.RawValueTypeName = "Int";
        var light = CreateCase("light");
        light.RawValue = "1";
        var dark = CreateCase("dark");
        dark.RawValue = "2";
        enumDecl.Cases.Add(light);
        enumDecl.Cases.Add(dark);
        enumDecl.Methods.Add(CreateRawValueInitializer(enumDecl, moduleDecl));

        Assert.False(enumDecl.CrossesAsCaseTag);
        var (csOutput, swiftOutput) = EmitEnum(enumDecl, typeDatabase);

        Assert.Contains("Light = 1,", csOutput);
        Assert.Contains("Dark = 2,", csOutput);
        Assert.DoesNotContain("_ToRawValue", swiftOutput);
        Assert.DoesNotContain("_FromRawValue", swiftOutput);
        Assert.DoesNotContain("declaration-order indices", csOutput);
    }

    [Theory]
    [InlineData("Int", false, true)]
    [InlineData("Swift.UInt8", false, true)]
    [InlineData("Int32", false, true)]
    [InlineData("Int", true, false)]
    [InlineData("String", false, false)]
    [InlineData("Double", false, false)]
    [InlineData(null, false, false)]
    public void CrossesAsCaseTag_OnlyForNonObjCIntegralEnums(string? rawValueTypeName, bool isObjC, bool expected)
    {
        var enumDecl = CreateEnumDecl("Shade", EmitterTestHelpers.CreateEmptyModule("TestModule"), isFrozen: true);
        enumDecl.RawValueTypeName = rawValueTypeName;
        enumDecl.IsObjC = isObjC;
        enumDecl.Cases.Add(CreateCase("light"));
        Assert.Equal(expected, enumDecl.CrossesAsCaseTag);
    }

    [Fact]
    public void Emit_IntRawValueEnum_AutoIncrementResumesAfterExplicit()
    {
        // Swift's raw-value assignment: an implicit case is previous + 1 (first implicit is
        // 0); an explicit `= N` resets the running counter. So a (implicit) = 0, b = 5
        // (explicit), c (implicit) = 6. Both C# members and the switches must mirror that.
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Code", moduleDecl, isFrozen: true);
        // Only an @objc enum's interface prints raw values (and its in-memory value is the raw value).
        enumDecl.IsObjC = true;
        enumDecl.RawValueTypeName = "Int";
        enumDecl.Cases.Add(CreateCase("a"));            // implicit -> 0
        var b = CreateCase("b");
        b.RawValue = "5";                                // explicit -> 5
        enumDecl.Cases.Add(b);
        enumDecl.Cases.Add(CreateCase("c"));            // implicit -> 6
        enumDecl.Methods.Add(CreateRawValueInitializer(enumDecl, moduleDecl));
        enumDecl.Methods.Add(CreateStaticMethod("current", enumDecl, moduleDecl));

        var (csOutput, swiftOutput) = EmitEnum(enumDecl, typeDatabase);

        Assert.Contains("A = 0,", csOutput);
        Assert.Contains("B = 5,", csOutput);
        Assert.Contains("C = 6,", csOutput);
        Assert.Contains("case .a: return 0", swiftOutput);
        Assert.Contains("case .b: return 5", swiftOutput);
        Assert.Contains("case .c: return 6", swiftOutput);
    }

    [Fact]
    public void Emit_IntRawValueEnum_NegativeRawValuesPreserved()
    {
        // Negative integer raw values (e.g. OSStatus-style error codes) must round-trip
        // verbatim into the C# member and the marshalling switches.
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("StorageError", moduleDecl, isFrozen: true);
        // Only an @objc enum's interface prints raw values (and its in-memory value is the raw value).
        enumDecl.IsObjC = true;
        enumDecl.RawValueTypeName = "Int32";
        var notFound = CreateCase("notFound");
        notFound.RawValue = "-1";
        var accessDenied = CreateCase("accessDenied");
        accessDenied.RawValue = "-2";
        enumDecl.Cases.Add(notFound);
        enumDecl.Cases.Add(accessDenied);
        enumDecl.Methods.Add(CreateRawValueInitializer(enumDecl, moduleDecl));
        enumDecl.Methods.Add(CreateStaticMethod("current", enumDecl, moduleDecl));

        var (csOutput, swiftOutput) = EmitEnum(enumDecl, typeDatabase);

        Assert.Contains("NotFound = -1,", csOutput);
        Assert.Contains("AccessDenied = -2,", csOutput);
        Assert.Contains("case .notFound: return -1", swiftOutput);
        Assert.Contains("case .accessDenied: return -2", swiftOutput);
    }

    [Fact]
    public void Emit_IntRawValueEnum_UnsignedRawValueAboveInt64Max_DegradesToOrdinals()
    {
        // An explicit raw value above Int64.MaxValue (a UInt64/UInt case) cannot be carried
        // as the signed 64-bit marshal scalar. Rather than silently mis-attributing that case
        // as auto-incremented, the WHOLE enum degrades to declaration-order ordinals so the
        // emitted C# member and the @_cdecl switch stay consistent by construction. (Full
        // unsigned-64-bit raw values are not yet supported end-to-end.)
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Flags", moduleDecl, isFrozen: true);
        // Only an @objc enum's interface prints raw values (and its in-memory value is the raw value).
        enumDecl.IsObjC = true;
        enumDecl.RawValueTypeName = "UInt64";
        var none = CreateCase("none");
        none.RawValue = "0";
        var all = CreateCase("all");
        all.RawValue = "18446744073709551615"; // UInt64.Max — exceeds Int64.MaxValue
        enumDecl.Cases.Add(none);
        enumDecl.Cases.Add(all);
        enumDecl.Methods.Add(CreateRawValueInitializer(enumDecl, moduleDecl));
        enumDecl.Methods.Add(CreateStaticMethod("current", enumDecl, moduleDecl));

        var (csOutput, swiftOutput) = EmitEnum(enumDecl, typeDatabase);

        // The unsigned raw type still selects the ulong backing (unchanged).
        Assert.Contains("public enum Flags : ulong", csOutput);
        // Degrades to declaration-order ordinals, NOT a mis-incremented mix, and the
        // out-of-range value never leaks into the emitted output.
        Assert.Contains("None = 0,", csOutput);
        Assert.Contains("All = 1,", csOutput);
        Assert.DoesNotContain("18446744073709551615", csOutput);
        Assert.DoesNotContain("18446744073709551615", swiftOutput);
        // The @_cdecl enum->scalar switch uses the same ordinals.
        Assert.Contains("case .none: return 0", swiftOutput);
        Assert.Contains("case .all: return 1", swiftOutput);
    }

    [Fact]
    public void Emit_IntRawValueEnum_ImplicitAutoIncrementOverflow_DegradesToOrdinals()
    {
        // A UInt64 enum can cross Int64.MaxValue via an IMPLICIT case: an explicit
        // Int64.MaxValue followed by an implicit case would auto-increment past the signed
        // 64-bit range. Every EXPLICIT value here fits `long`, so the degrade decision must
        // also account for the implicit auto-increment overflow — otherwise the running value
        // wraps to a negative literal, which a ulong-backed C# enum cannot hold (it would not
        // compile). The whole enum must instead degrade to declaration-order ordinals.
        var typeDatabase = CreateTypeDatabase();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Boundary", moduleDecl, isFrozen: true);
        // Only an @objc enum's interface prints raw values (and its in-memory value is the raw value).
        enumDecl.IsObjC = true;
        enumDecl.RawValueTypeName = "UInt64";
        var signedMax = CreateCase("signedMax");
        signedMax.RawValue = "9223372036854775807"; // Int64.MaxValue — fits long
        var next = CreateCase("next");               // implicit -> would overflow past Int64.MaxValue
        enumDecl.Cases.Add(signedMax);
        enumDecl.Cases.Add(next);
        enumDecl.Methods.Add(CreateRawValueInitializer(enumDecl, moduleDecl));
        enumDecl.Methods.Add(CreateStaticMethod("current", enumDecl, moduleDecl));

        var (csOutput, swiftOutput) = EmitEnum(enumDecl, typeDatabase);

        Assert.Contains("public enum Boundary : ulong", csOutput);
        Assert.Contains("SignedMax = 0,", csOutput);
        Assert.Contains("Next = 1,", csOutput);
        // No wrapped-overflow negative literal, and neither the explicit nor overflowed value leaks.
        Assert.DoesNotContain("-9223372036854775808", csOutput);
        Assert.DoesNotContain("9223372036854775807", csOutput);
        Assert.DoesNotContain("-9223372036854775808", swiftOutput);
        Assert.Contains("case .signedMax: return 0", swiftOutput);
        Assert.Contains("case .next: return 1", swiftOutput);
    }

    [Fact]
    public void Emit_EnumWithDataPayload_RecordsAppleSupplementReference()
    {
        // A payload case carrying Foundation.Data emits Swift.Foundation.Data text through
        // the enum construction/inspection/offset-marshalling arms. That type lives in the
        // SwiftBindings.Apple supplement; the csproj emitter only adds the supplement
        // PackageReference when the dependency is recorded, so a missed record ships a
        // binding whose own C# verify build fails CS0234 on 'Swift.Foundation' and the
        // generator refuses publication. The assertion pins that the enum emission path as
        // a whole records the dependency — any one of its arms recording satisfies it.
        var typeDatabase = CreateTypeDatabaseWithData();
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Attachment", moduleDecl, isFrozen: false);
        var dataCase = CreateCase("data");
        dataCase.AssociatedValues.Add(new NamedTypeSpec("Foundation.Data"));
        enumDecl.Cases.Add(dataCase);
        enumDecl.Cases.Add(CreateCase("none"));

        AppleSupplementReferences.Reset();
        try
        {
            var (csOutput, _) = EmitEnum(enumDecl, typeDatabase);

            // The Data arms did emit — this is what makes the supplement reference load-bearing.
            Assert.Contains("Swift.Foundation.Data.FromByteArray", csOutput);
            // The supplement dependency must be recorded so the consumer csproj references it.
            Assert.Contains("Foundation.Data", AppleSupplementReferences.Current);
        }
        finally
        {
            // The collector is [ThreadStatic]; leave the xunit worker thread clean so a
            // later test on the same thread doesn't observe this test's recorded state.
            AppleSupplementReferences.Reset();
        }
    }

    private static TypeDatabase CreateTypeDatabaseWithData()
    {
        // Foundation.Data as the shipped FoundationDatabase.xml registers it: a frozen
        // struct whose managed projection is Swift.Foundation.Data (the Apple supplement).
        var typeDatabase = CreateTypeDatabase();
        var foundationModule = new ModuleTypeDatabase(
            "Foundation", "/System/Library/Frameworks/Foundation.framework/Foundation");
        foundationModule.RegisterType(
            SwiftTypeName.FromModuleQualifiedName("Foundation.Data"),
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("Swift.Foundation", "Data"),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Foundation.Data"),
                MetadataAccessor = "$s10Foundation4DataVMa",
                Flags = TypeRecordFlags.Frozen,
                Kind = TypeRecordKind.Struct
            });
        typeDatabase.AddModuleDatabase(foundationModule);
        return typeDatabase;
    }

    #region Unavailable cases and enum initializers

    private static readonly AvailabilityAnnotation UnconditionallyUnavailable =
        new(null, null, null, null, false, true, null, "green");

    private static readonly AvailabilityAnnotation UnavailableOnIOS =
        new("iOS", null, null, null, false, true, null, null);

    private static EnumCaseDecl UnavailableCase(string name, AvailabilityAnnotation annotation, params TypeSpec[] payload)
    {
        var caseDecl = CreateCase(name);
        caseDecl.AvailabilityAnnotations = new List<AvailabilityAnnotation> { annotation };
        caseDecl.Unavailability = AvailabilityHelpers.DescribeUnavailability(caseDecl.AvailabilityAnnotations, ApplePlatform.iOS);
        caseDecl.AssociatedValues.AddRange(payload);
        return caseDecl;
    }

    /// <summary>
    /// Swift refuses to name an unavailable case outside an unavailable context, so a wrapper that
    /// switches over one or constructs one does not compile. A payload-free enum keeps its other
    /// cases, leaves the unavailable ones out of the C# enum and every wrapper table, and reports
    /// each as skipped.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Emit_SimpleEnumWithUnavailableCases_LeavesThemOutAndReportsThem(bool isFrozen)
    {
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Signal", moduleDecl, isFrozen);
        enumDecl.Cases.Add(CreateCase("green"));
        enumDecl.Cases.Add(UnavailableCase("go", UnconditionallyUnavailable));
        enumDecl.Cases.Add(UnavailableCase("desktopOnly", UnavailableOnIOS));
        enumDecl.Cases.Add(CreateCase("red"));

        var (cs, swift, report) = EmitReported(enumDecl, CreateXCFrameworkTypeDatabase());

        var values = SimpleEnumValues(cs, "Signal");
        Assert.Equal(new[] { "Green", "Red" }, values.Keys.OrderBy(k => k, StringComparer.Ordinal));
        if (isFrozen)
        {
            // The remaining cases keep the slot of their declaration order, so dropping a case never
            // renumbers the ones after it.
            Assert.Equal(0, values["Green"]);
            Assert.Equal(3, values["Red"]);
        }
        Assert.DoesNotMatch(@"\.go\b", swift);
        Assert.DoesNotMatch(@"\.desktopOnly\b", swift);

        var map = SimpleEnumCrossing.GetCaseMap(enumDecl);
        Assert.NotNull(map);
        Assert.Equal(new[] { "green", "red" }, map!.Cases!.Select(c => c.SwiftName));
        var definition = SimpleEnumCrossing.GetDefinition(map, "TestModule.Signal");
        Assert.DoesNotMatch(@"\.go\b", definition);
        Assert.DoesNotMatch(@"\.desktopOnly\b", definition);
        // An index naming an unnameable case has no case to become.
        Assert.Contains("default: return nil", definition);

        Assert.Contains(report!.SkippedItems, i => i.Name == "Go" && i.Reason == SkipReason.ModuleInternal
            && i.Details!.Contains("renamed to 'green'", StringComparison.Ordinal));
        Assert.Contains(report.SkippedItems, i => i.Name == "DesktopOnly" && i.Reason == SkipReason.ModuleInternal
            && i.Details!.Contains("iOS", StringComparison.Ordinal));
        AssertEmittedCSharpParses(cs);
    }

    /// <summary>
    /// An enum with payload cases loses only an unavailable case's factory, constant and reader,
    /// each reported, and its CaseTag names only the cases a consumer can hold.
    /// </summary>
    [Fact]
    public void Emit_PayloadEnumWithUnavailableCases_DropsOnlyTheirMembersAndReportsEach()
    {
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Event", moduleDecl, isFrozen: false);
        var started = CreateCase("started");
        started.AssociatedValues.Add(new NamedTypeSpec("Swift.Int"));
        enumDecl.Cases.Add(started);
        enumDecl.Cases.Add(UnavailableCase("begun", UnconditionallyUnavailable, new NamedTypeSpec("Swift.Int")));
        enumDecl.Cases.Add(UnavailableCase("closed", UnavailableOnIOS));
        enumDecl.Cases.Add(CreateCase("idle"));
        // A payload case the ABI omits because it is unavailable: known only from the interface.
        enumDecl.InterfaceOnlyUnavailableCases.Add(new InterfaceOnlyEnumCase("desktopOpened", "is unavailable on iOS (@available(iOS, unavailable))", HasPayload: true));
        // A payload-free one a resilient enum's ABI omits: a constant, with no reader.
        enumDecl.InterfaceOnlyUnavailableCases.Add(new InterfaceOnlyEnumCase("archived", "is unavailable (@available(*, unavailable))", HasPayload: false));

        var (cs, swift, report) = EmitReported(enumDecl, CreateXCFrameworkTypeDatabase());

        Assert.Contains("public static Event Started(", cs);
        Assert.Contains("public bool TryGetStarted(", cs);
        Assert.Matches(@"public static Event Idle\b", cs);
        Assert.DoesNotMatch(@"\bBegun\b(?!.*Unsupported)", string.Join("\n", cs.Split('\n').Where(l => !l.TrimStart().StartsWith("//", StringComparison.Ordinal))));
        Assert.DoesNotMatch(@"\bClosed\b", string.Join("\n", cs.Split('\n').Where(l => !l.TrimStart().StartsWith("//", StringComparison.Ordinal))));
        Assert.DoesNotMatch(@"\.begun\b", swift);
        Assert.DoesNotMatch(@"\.closed\b", swift);

        Assert.Contains(report!.SkippedItems, i => i.Name == "Begun" && i.Kind == BindingItemKind.Method && i.Reason == SkipReason.ModuleInternal);
        Assert.Contains(report.SkippedItems, i => i.Name == "TryGetBegun" && i.Reason == SkipReason.ModuleInternal);
        Assert.Contains(report.SkippedItems, i => i.Name == "Closed" && i.Kind == BindingItemKind.Property && i.Reason == SkipReason.ModuleInternal);
        Assert.Contains(report.SkippedItems, i => i.Name == "DesktopOpened" && i.Kind == BindingItemKind.Method && i.Reason == SkipReason.ModuleInternal);
        Assert.Contains(report.SkippedItems, i => i.Name == "TryGetDesktopOpened" && i.Reason == SkipReason.ModuleInternal);
        Assert.Contains(report.SkippedItems, i => i.Name == "Archived" && i.Kind == BindingItemKind.Property && i.Reason == SkipReason.ModuleInternal);
        Assert.DoesNotContain(report.SkippedItems, i => i.Name == "TryGetArchived");
        Assert.DoesNotContain("DesktopOpened", cs);
        Assert.DoesNotContain("Archived", cs);
        // The private map of the running library's case tags holds only cases a value can be.
        var tagMap = MemberBody(cs, "_swiftCaseTagMap =>");
        Assert.Contains("started", tagMap);
        Assert.DoesNotContain("begun", tagMap);
        Assert.DoesNotContain("closed", tagMap);
        AssertEmittedCSharpParses(cs);
    }

    // An XCFramework-mode database (a companion wrapper library) in which the enum itself resolves,
    // as the parser registers it, so its initializers' signatures name a known type.
    private static TypeDatabase CreateEnumInitializerTypeDatabase(EnumDecl enumDecl)
    {
        var typeDatabase = new TypeDatabase();
        var swiftModule = new ModuleTypeDatabase("Swift", "/usr/lib/swift/libswiftCore.dylib");
        foreach (var (name, csharp, accessor, flags, kind) in new[]
        {
            ("Swift.Int", CSharpTypeName.NIntType, "$sSiMa", TypeRecordFlags.Frozen, TypeRecordKind.Struct),
            ("Swift.Bool", CSharpTypeName.FromNamespaceAndName("System", "Boolean"), "$sSbMa", TypeRecordFlags.Frozen, TypeRecordKind.Struct),
            ("Swift.String", CSharpTypeName.FromNamespaceAndName("Swift", "SwiftString"), "$sSSMa", TypeRecordFlags.Frozen, TypeRecordKind.Struct),
            ("Swift.Optional", CSharpTypeName.FromNamespaceAndName("Swift", "SwiftOptional"), "$sSqMa", TypeRecordFlags.RequiresMemoryManagement, TypeRecordKind.Struct),
        })
        {
            swiftModule.RegisterType(SwiftTypeName.FromModuleQualifiedName(name), new TypeRecord
            {
                CSharpTypeName = csharp,
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName(name),
                MetadataAccessor = accessor,
                Flags = flags,
                Kind = kind,
            });
        }
        typeDatabase.AddModuleDatabase(swiftModule);
        var testModule = new ModuleTypeDatabase("TestModule", "/tmp/TestModule.dylib");
        testModule.RegisterType(enumDecl.SwiftTypeName, new TypeRecord
        {
            CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", enumDecl.Name),
            SwiftTypeName = enumDecl.SwiftTypeName,
            MetadataAccessor = enumDecl.MetadataAccessor,
            Flags = TypeRecordFlags.RequiresMemoryManagement,
            Kind = TypeRecordKind.Enum,
        });
        typeDatabase.AddModuleDatabase(testModule);
        typeDatabase.AsyncLibraryName = "TestModuleSwiftBindings";
        return typeDatabase;
    }

    private static MethodDecl CreateEnumInitializer(EnumDecl enumDecl, ModuleDecl moduleDecl,
        bool throws, bool failable, params (string Label, string SwiftType)[] parameters)
    {
        var signature = new List<ArgumentDecl>
        {
            new()
            {
                SwiftTypeSpec = new NamedTypeSpec($"TestModule.{enumDecl.Name}"),
                Name = string.Empty,
                PrivateName = string.Empty,
                IsInOut = false,
                IsGeneric = false,
                ParentDecl = null,
                ModuleDecl = moduleDecl
            }
        };
        foreach (var (label, swiftType) in parameters)
        {
            signature.Add(new()
            {
                SwiftTypeSpec = new NamedTypeSpec(swiftType),
                // As the parser writes it: an unlabeled parameter is named argN with no Swift label.
                Name = label == "_" ? $"arg{signature.Count - 1}" : label,
                OriginalSwiftName = label == "_" ? null : label,
                PrivateName = label == "_" ? "value" : label,
                IsInOut = false,
                IsGeneric = false,
                ParentDecl = null,
                ModuleDecl = moduleDecl
            });
        }
        return new MethodDecl
        {
            Name = "init",
            MangledName = $"$s10TestModule{enumDecl.Name.Length}{enumDecl.Name}O{string.Concat(parameters.Select(p => p.Label))}cfC",
            MethodType = MethodType.Static,
            IsConstructor = true,
            IsFailable = failable,
            CSSignature = signature,
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = enumDecl,
            ModuleDecl = moduleDecl,
            Throws = throws,
            IsAsync = false,
            IsSynthesizedAccessor = false
        };
    }

    /// <summary>
    /// A payload enum binds its initializers through the constructor path, as a struct does: a
    /// public constructor per initializer (a throwing one included) and a <c>TryCreate</c> factory
    /// for a failable one, each counted as emitted. A module-internal initializer is still reported
    /// skipped, and the RawRepresentable initializer FromRawValue binds is the one reported wrapped.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Emit_PayloadEnumInitializers_BindThroughTheConstructorPath(bool rawRepresentable)
    {
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Status", moduleDecl, isFrozen: false);
        var count = CreateCase("count");
        count.AssociatedValues.Add(new NamedTypeSpec("Swift.Int"));
        enumDecl.Cases.Add(count);
        enumDecl.Cases.Add(CreateCase("empty"));
        if (rawRepresentable)
        {
            enumDecl.RawValueTypeName = "Int";
            enumDecl.Methods.Add(CreateRawValueInitializer(enumDecl, moduleDecl));
        }
        enumDecl.Methods.Add(CreateEnumInitializer(enumDecl, moduleDecl, throws: false, failable: false, ("_", "Swift.Int")));
        enumDecl.Methods.Add(CreateEnumInitializer(enumDecl, moduleDecl, throws: false, failable: true, ("code", "Swift.Int")));
        enumDecl.Methods.Add(CreateEnumInitializer(enumDecl, moduleDecl, throws: true, failable: false, ("parsing", "Swift.String"), ("strict", "Swift.Bool")));
        var hidden = CreateEnumInitializer(enumDecl, moduleDecl, throws: false, failable: false, ("hidden", "Swift.Int"));
        hidden.IsModuleInternal = true;
        enumDecl.Methods.Add(hidden);

        var (cs, swift, report) = EmitReported(enumDecl, CreateEnumInitializerTypeDatabase(enumDecl));

        var skippedInits = report!.SkippedItems.Where(i => i.Kind == BindingItemKind.Method && i.Name.StartsWith("init", StringComparison.Ordinal)).ToList();
        var internalInit = Assert.Single(skippedInits);
        Assert.Equal(SkipReason.ModuleInternal, internalInit.Reason);
        Assert.DoesNotContain("// Unsupported: method 'Status.init", cs);
        Assert.Matches(@"public Status\(\s*nint ", cs);
        Assert.Matches(@"public static bool TryCreate\w*\(\s*nint code, out Status ", cs);
        Assert.Matches(@"public Status\(\s*string \w+,\s*bool strict\)", cs);
        // The payload is allocated once the arguments are marshalled, right before the call: a
        // conversion that throws leaves no owning handle over memory Swift never wrote.
        var allocations = Regex.Matches(cs, @"_payload = new [^\n]*SwiftSafeHandle[^\n]*\n\s*var resultPtr = [^\n]*\n\s*bool __payloadWritten = false;\s*try\s*\{\s*PInvoke_init_");
        Assert.Equal(2, allocations.Count);
        // Allocated exactly once per member: a second allocation would redeclare resultPtr.
        Assert.All(Regex.Split(cs, @"\bpublic "), member =>
            Assert.True(Regex.Matches(member, @"var resultPtr = ").Count <= 1, member));
        var throwingCtor = Regex.Match(cs, @"public Status\(\s*string \w+,\s*bool strict\)");
        Assert.True(cs.IndexOf("_payload = new", throwingCtor.Index, StringComparison.Ordinal)
            > cs.IndexOf("parsing", throwingCtor.Index + throwingCtor.Length, StringComparison.Ordinal),
            "the string argument is converted before the payload is allocated");
        // The throwing initializer's error surfaces as an exception. A payload Swift never wrote
        // (it threw, or a conversion or guard threw before the call) is not destroyed: the call sits
        // in a region whose flag Swift's write sets, and whose finally marks the payload consumed.
        Assert.Matches(@"(CreateSyncException|ThrowSwiftError)\(errorPtr", cs);
        Assert.Matches(@"bool __payloadWritten = false;\s*try\s*\{\s*PInvoke_init_\w+\(resultPtr, out var errorPtr[^;]*;\s*__payloadWritten = errorPtr == ", cs);
        Assert.Matches(@"finally\s*\{\s*if \(!__payloadWritten\)\s*_payload\.MarkConsumed\(\);", cs);
        // Every constructor calls a @_cdecl wrapper this run wrote.
        var entryPoints = Regex.Matches(cs, "EntryPoint = \"(SBW_TestModule_Status_init_[0-9A-F]+)\"").Select(m => m.Groups[1].Value).ToList();
        Assert.Equal(3, entryPoints.Count);
        foreach (var entryPoint in entryPoints)
            Assert.Contains($"@_cdecl(\"{entryPoint}\")", swift);
        Assert.DoesNotContain("init(hidden:)", cs);

        if (rawRepresentable)
        {
            Assert.Contains(" FromRawValue(", cs);
            Assert.Contains(report.WrappedItems, w => w.Name == "init" && w.EmittedName == "FromRawValue");
        }
        else
        {
            Assert.DoesNotContain(report.WrappedItems, w => w.Name == "init");
        }
        AssertEmittedCSharpParses(cs);
    }

    /// <summary>
    /// A generic enum's constructor wrapper has no static-factory form for an enum, so its
    /// initializers stay reported skipped, with a marker in the binding and no constructor.
    /// </summary>
    [Fact]
    public void Emit_GenericPayloadEnumInitializers_StayReportedSkipped()
    {
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Box", moduleDecl, isFrozen: false);
        enumDecl.GenericParameters.Add(new GenericArgumentDecl(
            "τ_0_0", "T", new List<GenericParameterConformance>(), new List<GenericParameterConformance>()));
        var count = CreateCase("count");
        count.AssociatedValues.Add(new NamedTypeSpec("Swift.Int"));
        enumDecl.Cases.Add(count);
        enumDecl.Methods.Add(CreateEnumInitializer(enumDecl, moduleDecl, throws: false, failable: false, ("_", "Swift.Int")));

        var (cs, _, report) = EmitReported(enumDecl, CreateXCFrameworkTypeDatabase());

        var skipped = Assert.Single(report!.SkippedItems, i => i.Kind == BindingItemKind.Method && i.Name == "init");
        Assert.Equal(SkipReason.MissingHandler, skipped.Reason);
        Assert.Contains("generic", skipped.Details);
        Assert.Contains("// Unsupported: method 'Box.init(_:)'", cs);
        Assert.DoesNotContain("SBW_TestModule_Box_init_", cs);
    }

    /// <summary>
    /// An enum the ABI lists no case of (every case unavailable here) binds as a caseless enum; the
    /// cases it leaves out and its initializers are still reported, not lost.
    /// </summary>
    [Fact]
    public void Emit_EnumWithOnlyUnavailableCases_ReportsTheCasesAndInitializers()
    {
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Retired", moduleDecl, isFrozen: false);
        enumDecl.InterfaceOnlyUnavailableCases.Add(new InterfaceOnlyEnumCase("legacy", "is unavailable (@available(*, unavailable))", HasPayload: true));
        enumDecl.Methods.Add(CreateEnumInitializer(enumDecl, moduleDecl, throws: false, failable: false, ("_", "Swift.Int")));

        var (cs, _, report) = EmitReported(enumDecl, CreateXCFrameworkTypeDatabase());

        Assert.Contains(report!.SkippedItems, i => i.Name == "Legacy" && i.Kind == BindingItemKind.Method && i.Reason == SkipReason.ModuleInternal);
        Assert.Contains(report.SkippedItems, i => i.Name == "TryGetLegacy" && i.Reason == SkipReason.ModuleInternal);
        Assert.Contains(report.SkippedItems, i => i.Name == "init" && i.Reason == SkipReason.MissingHandler);
        Assert.Contains("// Unsupported: method 'Retired.init(_:)'", cs);
        AssertEmittedCSharpParses(cs);
    }

    /// <summary>
    /// A RawRepresentable enum none of whose cases is available here gets no raw-value conversion,
    /// and its <c>init(rawValue:)</c> is reported withheld for that reason: whether the ABI lists the
    /// unavailable cases (a frozen enum, bound as a class here for its nested type) or omits them
    /// (a resilient one, bound caseless).
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Emit_RawValueEnumWithNoAvailableCase_ReportsItsInitializerWithheld(bool abiListsCases)
    {
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Mode", moduleDecl, isFrozen: abiListsCases);
        enumDecl.RawValueTypeName = "Int";
        if (abiListsCases)
        {
            enumDecl.Cases.Add(UnavailableCase("old", UnconditionallyUnavailable));
            enumDecl.Cases.Add(UnavailableCase("desktop", UnavailableOnIOS));
            enumDecl.Types.Add(CreateEnumDecl("Detail", moduleDecl, isFrozen: false));
        }
        else
        {
            enumDecl.InterfaceOnlyUnavailableCases.Add(new InterfaceOnlyEnumCase("old", "is unavailable (@available(*, unavailable))", HasPayload: false));
        }
        enumDecl.Methods.Add(CreateRawValueInitializer(enumDecl, moduleDecl));

        var (cs, _, report) = EmitReported(enumDecl, CreateXCFrameworkTypeDatabase());

        Assert.DoesNotContain(" FromRawValue(", cs);
        var init = Assert.Single(report!.SkippedItems, i => i.Kind == BindingItemKind.Method && i.Name == "init");
        Assert.Equal(SkipReason.ModuleInternal, init.Reason);
        Assert.Contains("payload-free case of the enum is unavailable", init.Details);
        Assert.Contains("// Unsupported: method 'Mode.init(rawValue:)'", cs);
        Assert.Contains(report.SkippedItems, i => i.Name == "Old" && i.Reason == SkipReason.ModuleInternal);
        AssertEmittedCSharpParses(cs);
    }

    /// <summary>
    /// When the raw-value factory is refused (here: a String raw value without a wrapper library),
    /// the RawRepresentable initializer it would have bound is reported withheld for the same
    /// reason, and the factory's own marker is the only one written for it.
    /// </summary>
    [Fact]
    public void Emit_RefusedRawValueFactory_ReportsItsInitializerWithheldForTheSameReason()
    {
        var module = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var declaration = CreateEnumDecl("Label", module, isFrozen: false);
        declaration.RawValueTypeName = "String";
        declaration.Cases.Add(CreateCase("first"));
        var payload = CreateCase("payload");
        payload.AssociatedValues.Add(new NamedTypeSpec("Swift.Int"));
        declaration.Cases.Add(payload);
        declaration.Methods.Add(CreateStringRawValueInitializer(declaration, module));

        var (cs, _, report) = EmitReported(declaration, CreateTypeDatabaseWithString());

        Assert.Contains("Unsupported: method 'Label.FromRawValue'", cs);
        var init = Assert.Single(report!.SkippedItems, i => i.Kind == BindingItemKind.Method && i.Name == "init");
        Assert.Equal(SkipReason.UnsupportedSignature, init.Reason);
        Assert.Contains("raw-value conversion, which is withheld", init.Details);
        Assert.DoesNotContain("Label.init(rawValue:)", cs);
        Assert.DoesNotContain(report.WrappedItems, w => w.Name == "init");
    }

    /// <summary>
    /// A payload-free enum binds as a C# enum, which carries no constructor: its raw-value
    /// initializer is stood in for by the enum's own conversions, and its other initializers become
    /// extension-class factories that call a wrapper. Without a wrapper library there is nothing for
    /// such a factory to call, so the initializer is reported skipped for that reason.
    /// </summary>
    [Fact]
    public void Emit_SimpleEnumInitializers_WithoutAWrapperLibrary_ReportOnlyTheRawValueOneAsCovered()
    {
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Level", moduleDecl, isFrozen: true);
        enumDecl.RawValueTypeName = "Int";
        var low = CreateCase("low");
        low.RawValue = "0";
        var high = CreateCase("high");
        high.RawValue = "1";
        enumDecl.Cases.Add(low);
        enumDecl.Cases.Add(high);
        enumDecl.Methods.Add(CreateRawValueInitializer(enumDecl, moduleDecl));
        enumDecl.Methods.Add(CreateEnumInitializer(enumDecl, moduleDecl, throws: false, failable: true, ("name", "Swift.Int")));

        var (cs, _, report) = EmitReported(enumDecl, CreateTypeDatabase());

        Assert.Equal(1, report!.SynthesizedMembers);
        var skipped = Assert.Single(report.SkippedItems, i => i.Kind == BindingItemKind.Method);
        Assert.Equal(SkipReason.MissingHandler, skipped.Reason);
        Assert.Contains("init?(name:)", skipped.Details);
        Assert.Contains("wrapper library", skipped.Details);
        Assert.Contains("// Unsupported: method 'Level.init?(name:)'", cs);
        Assert.DoesNotContain("TryCreate", cs);
        AssertEmittedCSharpParses(cs);
    }

    /// <summary>
    /// With a wrapper library the same enum's failable initializer becomes a <c>TryCreate</c>
    /// factory on the extension class, reported emitted.
    /// </summary>
    [Fact]
    public void Emit_SimpleEnumInitializers_WithAWrapperLibrary_BecomeExtensionFactories()
    {
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Level", moduleDecl, isFrozen: true);
        enumDecl.RawValueTypeName = "Int";
        var low = CreateCase("low");
        low.RawValue = "0";
        var high = CreateCase("high");
        high.RawValue = "1";
        enumDecl.Cases.Add(low);
        enumDecl.Cases.Add(high);
        enumDecl.Methods.Add(CreateRawValueInitializer(enumDecl, moduleDecl));
        enumDecl.Methods.Add(CreateEnumInitializer(enumDecl, moduleDecl, throws: false, failable: true, ("name", "Swift.Int")));

        var (cs, swift, report) = EmitReported(enumDecl, CreateXCFrameworkTypeDatabase());

        Assert.DoesNotContain(report!.SkippedItems, i => i.Kind == BindingItemKind.Method && i.Name == "init");
        Assert.Matches(@"public static unsafe bool TryCreate\(nint name, out Level result\)", cs);
        Assert.Contains("guard let result = TestModule.Level(name: name) else", swift);
        AssertEmittedCSharpParses(cs);
    }

    /// <summary>
    /// A static property of the enum is a member of its extension class too, so an initializer
    /// whose factory would take its name is reported rather than emitted beside it.
    /// </summary>
    [Fact]
    public void Emit_SimpleEnumInitializer_WhoseFactoryNameAStaticPropertyHolds_IsReported()
    {
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var enumDecl = CreateEnumDecl("Level", moduleDecl, isFrozen: true);
        enumDecl.RawValueTypeName = "Int";
        var low = CreateCase("low");
        low.RawValue = "0";
        enumDecl.Cases.Add(low);
        enumDecl.Methods.Add(CreateRawValueInitializer(enumDecl, moduleDecl));
        enumDecl.Methods.Add(CreateEnumInitializer(enumDecl, moduleDecl, throws: false, failable: false, ("index", "Swift.Int")));
        enumDecl.Properties.Add(CreateStaticIntProperty("create", enumDecl, moduleDecl));

        var (cs, _, report) = EmitReported(enumDecl, CreateXCFrameworkTypeDatabase());

        var skipped = Assert.Single(report!.SkippedItems, i => i.Kind == BindingItemKind.Method && i.Name == "init");
        Assert.Equal(SkipReason.DuplicateSignature, skipped.Reason);
        Assert.DoesNotContain("SBW_TestModule_Level_init_", cs);
    }

    #endregion
}
