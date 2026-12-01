// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System.IO;
using Xunit;

namespace BindingsGeneration.Tests;

public class AvailabilityAttributeEmitterTests
{
    private static (CSharpWriter, StringWriter) CreateWriter()
    {
        var stringWriter = new StringWriter();
        var csWriter = new CSharpWriter(stringWriter);
        return (csWriter, stringWriter);
    }

    private static BaseDecl CreateDecl(List<AvailabilityAnnotation> annotations = null)
    {
        return new StructDecl
        {
            Name = "TestType",
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.TestType"),
            MangledName = "$s",
            Properties = new(),
            Methods = new(),
            Types = new(),
            Operators = new(),
            GenericParameters = new(),
            Conformances = new List<TypeConformance>(),
            ParentDecl = null!,
            ModuleDecl = null!,
            IsFrozen = true,
            MetadataAccessor = "",
            AvailabilityAnnotations = annotations
        };
    }

    [Fact]
    public void NoAnnotations_NoOutput()
    {
        var (csWriter, stringWriter) = CreateWriter();
        var decl = CreateDecl(null);
        AvailabilityAttributeEmitter.EmitAvailabilityAttributes(csWriter, decl);
        Assert.Equal("", stringWriter.ToString());
    }

    [Theory]
    [InlineData("iOS", "16.0", "ios16.0")]
    [InlineData("macOS", "13", "macos13.0")]
    public void IntroducedFloor_EmitsTheSupportedOSPlatformAttribute(string platform, string version, string expected)
    {
        var (csWriter, stringWriter) = CreateWriter();
        AvailabilityAttributeEmitter.EmitAvailabilityAttributes(csWriter, CreateDecl(Intro(platform, version)));
        csWriter.Flush();

        Assert.Contains($"[global::System.Runtime.Versioning.SupportedOSPlatform(\"{expected}\")]", stringWriter.ToString());
    }

    [Fact]
    public void ARaisedFloor_EmitsOneSupportedOSPlatformPerPlatform_AtTheHighestVersion()
    {
        // An inferred OS floor sits beside the declared one; CA1416 must see only the raised floor.
        var (csWriter, stringWriter) = CreateWriter();
        var decl = CreateDecl(new List<AvailabilityAnnotation>
        {
            new("iOS", "16.0", null, null, false, false, null, null),
            new("macOS", "13.0", null, null, false, false, null, null),
            new("iOS", "27.2", null, null, false, false, null, null) { IsRuntimeSupportFloor = true, IsInferredOsFloor = true },
        });
        AvailabilityAttributeEmitter.EmitAvailabilityAttributes(csWriter, decl);
        csWriter.Flush();
        var output = stringWriter.ToString();
        Assert.Contains("SupportedOSPlatform(\"ios27.2\")", output);
        Assert.DoesNotContain("ios16.0", output);
        Assert.Contains("SupportedOSPlatform(\"macos13.0\")", output);
        Assert.Equal(2, output.Split("SupportedOSPlatform(").Length - 1);
    }

    [Fact]
    public void UnconditionalDeprecated_TypeLevel_EmitsObsolete()
    {
        var (csWriter, stringWriter) = CreateWriter();
        var decl = CreateDecl(new List<AvailabilityAnnotation>
        {
            new(null, null, null, null, true, false, "Use NewType instead", null)
        });
        AvailabilityAttributeEmitter.EmitAvailabilityAttributes(csWriter, decl, emitObsolete: true);
        csWriter.Flush();
        Assert.Contains("[Obsolete(\"Use NewType instead\")]", stringWriter.ToString());
    }

    [Fact]
    public void UnconditionalDeprecated_MethodLevel_NoObsolete()
    {
        var (csWriter, stringWriter) = CreateWriter();
        var decl = CreateDecl(new List<AvailabilityAnnotation>
        {
            new(null, null, null, null, true, false, "Old API", null)
        });
        AvailabilityAttributeEmitter.EmitAvailabilityAttributes(csWriter, decl, emitObsolete: false);
        csWriter.Flush();
        Assert.DoesNotContain("[Obsolete", stringWriter.ToString());
    }

    [Fact]
    public void GetDeprecationMessage_ReturnsMessage()
    {
        var decl = CreateDecl(new List<AvailabilityAnnotation>
        {
            new(null, null, null, null, true, false, "Old API", null)
        });
        var msg = AvailabilityAttributeEmitter.GetDeprecationMessage(decl);
        Assert.Equal("Old API", msg);
    }

    [Fact]
    public void DeprecatedWithRenamed_EmitsUseXInstead()
    {
        var (csWriter, stringWriter) = CreateWriter();
        var decl = CreateDecl(new List<AvailabilityAnnotation>
        {
            new(null, null, null, null, true, false, null, "newName")
        });
        AvailabilityAttributeEmitter.EmitAvailabilityAttributes(csWriter, decl, emitObsolete: true);
        csWriter.Flush();
        Assert.Contains("[Obsolete(\"Use newName instead.\")]", stringWriter.ToString());
    }

    // .NET has no visionOS platform, so a "visionos" platform name draws CA1418 ("not a known
    // platform name") on every attribute and OperatingSystem.IsOSPlatform guard clause. Every
    // emission path drops visionOS and keeps the platforms .NET knows.

    // watchOS is dropped too: no .NET project targets it, so a "watchos" entry only widens a member's
    // supported-platform list past what the Apple types it calls declare (CMTimeRange is iOS, Mac
    // Catalyst, macOS and tvOS), and CA1416 then reports every such call in a self-built Apple
    // binding as reachable on watchOS.

    private static List<AvailabilityAnnotation> IosAnd(string platform) => new()
    {
        new("iOS", "17.0", "18.0", null, false, false, null, null),
        new(platform, "1.0", "2.0", "3.0", false, false, null, null),
    };

    [Theory]
    [InlineData("visionOS")]
    [InlineData("watchOS")]
    public void UntargetablePlatform_IsDroppedFromAttributesAndRuntimeGuard(string platform)
    {
        var annotations = IosAnd(platform);
        var (declWriter, declOutput) = CreateWriter();
        AvailabilityAttributeEmitter.EmitAvailabilityAttributes(declWriter, CreateDecl(annotations));
        declWriter.Flush();
        var declaration = declOutput.ToString();
        Assert.DoesNotContain(platform, declaration, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("[global::System.Runtime.Versioning.SupportedOSPlatform(\"ios17.0\")]", declaration);
        Assert.Contains("[global::System.Runtime.Versioning.ObsoletedOSPlatform(\"ios18.0\")]", declaration);

        var (attrWriter, attrOutput) = CreateWriter();
        AvailabilityAttributeEmitter.EmitSupportedOSPlatformsFromAnnotations(attrWriter, annotations);
        attrWriter.Flush();
        var attributes = attrOutput.ToString();
        Assert.DoesNotContain(platform, attributes, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("[global::System.Runtime.Versioning.SupportedOSPlatform(\"ios17.0\")]", attributes);

        var (guardWriter, guardOutput) = CreateWriter();
        AvailabilityAttributeEmitter.EmitRuntimeAvailabilityGuard(guardWriter, annotations, "Foo");
        guardWriter.Flush();
        var guard = guardOutput.ToString();
        Assert.DoesNotContain(platform, guard, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("IsOSPlatformVersionAtLeast(\"ios\", 17, 0)", guard);
    }

    [Theory]
    [InlineData("visionOS")]
    [InlineData("watchOS")]
    public void UntargetablePlatform_Only_EmitsNothing(string platform)
    {
        // A visionOS- or watchOS-only floor must not become a "supported only on" list, which CA1416
        // would read as "unsupported on iOS".
        var only = new List<AvailabilityAnnotation> { new(platform, "1.0", null, null, false, false, null, null) };
        var (csWriter, stringWriter) = CreateWriter();
        AvailabilityAttributeEmitter.EmitAvailabilityAttributes(csWriter, CreateDecl(only));
        AvailabilityAttributeEmitter.EmitRuntimeAvailabilityGuard(csWriter, only, "Foo");
        csWriter.Flush();
        Assert.Equal("", stringWriter.ToString());
        Assert.Null(AvailabilityAttributeEmitter.BuildIsAvailableCondition(only));
    }

    [Fact]
    public void iOSDeprecatedVersion_EmitsObsoletedOSPlatform()
    {
        var (csWriter, stringWriter) = CreateWriter();
        var decl = CreateDecl(new List<AvailabilityAnnotation>
        {
            new("iOS", "10", "12", null, false, false, null, null)
        });
        AvailabilityAttributeEmitter.EmitAvailabilityAttributes(csWriter, decl);
        csWriter.Flush();
        var output = stringWriter.ToString();
        Assert.Contains("[global::System.Runtime.Versioning.SupportedOSPlatform(\"ios10.0\")]", output);
        Assert.Contains("[global::System.Runtime.Versioning.ObsoletedOSPlatform(\"ios12.0\")]", output);
    }

    [Theory]
    [InlineData("13", null)]
    [InlineData("16", "ios16.0")]
    public void MemberAttribute_EmitsOnlyAFloorTheParentDoesNotCover(string memberVersion, string expected)
    {
        var parent = CreateDecl(Intro("iOS", "13"));
        var member = CreateDecl(Intro("iOS", memberVersion));
        var (csWriter, stringWriter) = CreateWriter();
        AvailabilityAttributeEmitter.EmitAvailabilityAttributes(csWriter, member, parent);
        csWriter.Flush();

        if (expected is null)
            Assert.DoesNotContain("SupportedOSPlatform", stringWriter.ToString());
        else
            Assert.Contains($"[global::System.Runtime.Versioning.SupportedOSPlatform(\"{expected}\")]", stringWriter.ToString());
    }

    [Fact]
    public void MultiplePlatforms_MultipleAttributes()
    {
        var (csWriter, stringWriter) = CreateWriter();
        var decl = CreateDecl(new List<AvailabilityAnnotation>
        {
            new("iOS", "13", null, null, false, false, null, null),
            new("macOS", "10.15", null, null, false, false, null, null),
            new("tvOS", "13", null, null, false, false, null, null)
        });
        AvailabilityAttributeEmitter.EmitAvailabilityAttributes(csWriter, decl);
        csWriter.Flush();
        var output = stringWriter.ToString();
        Assert.Contains("ios13.0", output);
        Assert.Contains("macos10.15", output);
        Assert.Contains("tvos13.0", output);
    }

    // --- Swift @available propagation to @_cdecl wrappers ---

    [Fact]
    public void EmitCdeclAnnotation_WithAvailability_EmitsSwiftAvailable()
    {
        var sw = new StringWriter();
        var swiftWriter = new SwiftWriter(sw);
        var annotations = new List<AvailabilityAnnotation>
        {
            new("iOS", "16.0", null, null, false, false, null, null)
        };

        WrapperEmitterHelpers.EmitCdeclAnnotation(swiftWriter, "SBW_Test_Symbol", false, annotations);

        var output = sw.ToString();
        Assert.Contains("@available(iOS 16.0, *)", output);
        Assert.Contains("@_cdecl(\"SBW_Test_Symbol\")", output);
    }

    [Fact]
    public void EmitCdeclAnnotation_NoAvailability_NoSwiftAvailable()
    {
        var sw = new StringWriter();
        var swiftWriter = new SwiftWriter(sw);

        WrapperEmitterHelpers.EmitCdeclAnnotation(swiftWriter, "SBW_Test_Symbol", false);

        var output = sw.ToString();
        Assert.DoesNotContain("@available", output);
        Assert.Contains("@_cdecl(\"SBW_Test_Symbol\")", output);
    }

    [Fact]
    public void EmitCdeclAnnotation_MultiplePlatforms_EmitsMultipleAvailable()
    {
        var sw = new StringWriter();
        var swiftWriter = new SwiftWriter(sw);
        var annotations = new List<AvailabilityAnnotation>
        {
            new("iOS", "16.0", null, null, false, false, null, null),
            new("macOS", "13", null, null, false, false, null, null)
        };

        WrapperEmitterHelpers.EmitCdeclAnnotation(swiftWriter, "SBW_Test_Symbol", false, annotations);

        var output = sw.ToString();
        Assert.Contains("@available(iOS 16.0, *)", output);
        Assert.Contains("@available(macOS 13, *)", output);
    }

    [Fact]
    public void EmitCdeclAnnotation_AvailabilityBeforeCdecl()
    {
        var sw = new StringWriter();
        var swiftWriter = new SwiftWriter(sw);
        var annotations = new List<AvailabilityAnnotation>
        {
            new("iOS", "16.0", null, null, false, false, null, null)
        };

        WrapperEmitterHelpers.EmitCdeclAnnotation(swiftWriter, "SBW_Test_Symbol", true, annotations);

        var output = sw.ToString();
        // @available should appear before @MainActor and @_cdecl
        var availableIdx = output.IndexOf("@available");
        var mainActorIdx = output.IndexOf("@MainActor");
        var cdeclIdx = output.IndexOf("@_cdecl");
        Assert.True(availableIdx < mainActorIdx, "@available should come before @MainActor");
        Assert.True(mainActorIdx < cdeclIdx, "@MainActor should come before @_cdecl");
    }

    [Fact]
    public void EmitCdeclAnnotation_ParentTypeAvailability_Propagated()
    {
        var sw = new StringWriter();
        var swiftWriter = new SwiftWriter(sw);

        // Parent type has @available(iOS 16.0, *), member has no annotation
        var parentDecl = CreateDecl(new List<AvailabilityAnnotation>
        {
            new("iOS", "16.0", null, null, false, false, null, null)
        });
        var merged = WrapperEmitterHelpers.MergeAvailability(null, parentDecl);

        WrapperEmitterHelpers.EmitCdeclAnnotation(swiftWriter, "SBW_Test", false, merged);

        var output = sw.ToString();
        Assert.Contains("@available(iOS 16.0, *)", output);
    }

    [Fact]
    public void EmitCdeclAnnotation_ParentAndMemberAvailability_BothEmitted()
    {
        var sw = new StringWriter();
        var swiftWriter = new SwiftWriter(sw);

        // Parent type: iOS 15, member: macOS 13
        var parentDecl = CreateDecl(new List<AvailabilityAnnotation>
        {
            new("iOS", "15.0", null, null, false, false, null, null)
        });
        var memberAnnotations = new List<AvailabilityAnnotation>
        {
            new("macOS", "13", null, null, false, false, null, null)
        };
        var merged = WrapperEmitterHelpers.MergeAvailability(memberAnnotations, parentDecl);

        WrapperEmitterHelpers.EmitCdeclAnnotation(swiftWriter, "SBW_Test", false, merged);

        var output = sw.ToString();
        Assert.Contains("@available(iOS 15.0, *)", output);
        Assert.Contains("@available(macOS 13, *)", output);
    }

    [Fact]
    public void EmitCdeclAnnotation_DuplicatePlatform_Deduplicated()
    {
        var sw = new StringWriter();
        var swiftWriter = new SwiftWriter(sw);

        // Both parent and member have iOS 16.0
        var parentDecl = CreateDecl(new List<AvailabilityAnnotation>
        {
            new("iOS", "16.0", null, null, false, false, null, null)
        });
        var memberAnnotations = new List<AvailabilityAnnotation>
        {
            new("iOS", "16.0", null, null, false, false, null, null)
        };
        var merged = WrapperEmitterHelpers.MergeAvailability(memberAnnotations, parentDecl);

        WrapperEmitterHelpers.EmitCdeclAnnotation(swiftWriter, "SBW_Test", false, merged);

        var output = sw.ToString();
        // Should only appear once despite being in both parent and member
        var count = output.Split("@available(iOS 16.0, *)").Length - 1;
        Assert.Equal(1, count);
    }

    [Fact]
    public void MergeAvailability_NoParentDecl_ReturnsMemberOnly()
    {
        var memberAnnotations = new List<AvailabilityAnnotation>
        {
            new("iOS", "16.0", null, null, false, false, null, null)
        };
        var result = WrapperEmitterHelpers.MergeAvailability(memberAnnotations, null);
        Assert.NotNull(result);
        Assert.Single(result!);
        Assert.Equal("iOS", result![0].Platform);
        Assert.Equal("16.0", result[0].IntroducedVersion);
    }

    [Fact]
    public void MergeAvailability_NoMemberAnnotations_ReturnsParentOnly()
    {
        var parentDecl = CreateDecl(new List<AvailabilityAnnotation>
        {
            new("iOS", "15.0", null, null, false, false, null, null)
        });
        var result = WrapperEmitterHelpers.MergeAvailability(null, parentDecl);
        Assert.NotNull(result);
        Assert.Single(result!);
        Assert.Equal("iOS", result![0].Platform);
    }

    [Fact]
    public void EmitFromAnnotations_EmitsStrictestPerPlatform()
    {
        // When a specialization merges availability from method + parent + conformer,
        // the same platform can appear multiple times with different versions. The
        // emitter must keep the strictest (highest) version per platform to avoid
        // under-guarding a call site that needs the tighter floor.
        var (csWriter, stringWriter) = CreateWriter();
        var annotations = new List<AvailabilityAnnotation>
        {
            new("iOS", "13.0", null, null, false, false, null, null),
            new("iOS", "26.0", null, null, false, false, null, null),
        };

        AvailabilityAttributeEmitter.EmitSupportedOSPlatformsFromAnnotations(
            csWriter, annotations);
        csWriter.Flush();

        var output = stringWriter.ToString();
        Assert.Contains("SupportedOSPlatform(\"ios26.0\")", output);
        Assert.DoesNotContain("SupportedOSPlatform(\"ios13.0\")", output);
    }

    [Fact]
    public void EmitFromAnnotations_SkipsPlatformsCoveredByParent()
    {
        // Parent class carries iOS 13 — specialization doesn't need to repeat it.
        // But if the specialization adds iOS 26 (conformer floor), that MUST emit.
        var (csWriter, stringWriter) = CreateWriter();
        var annotations = new List<AvailabilityAnnotation>
        {
            new("iOS", "13.0", null, null, false, false, null, null),
            new("iOS", "26.0", null, null, false, false, null, null),
        };
        var parentAnnotations = new List<AvailabilityAnnotation>
        {
            new("iOS", "13.0", null, null, false, false, null, null),
        };

        AvailabilityAttributeEmitter.EmitSupportedOSPlatformsFromAnnotations(
            csWriter, annotations, parentAnnotations);
        csWriter.Flush();

        var output = stringWriter.ToString();
        Assert.Contains("SupportedOSPlatform(\"ios26.0\")", output);
        Assert.DoesNotContain("SupportedOSPlatform(\"ios13.0\")", output);
    }

    [Fact]
    public void EmitFromAnnotations_EmptyOrNull_NoOutput()
    {
        var (csWriter, stringWriter) = CreateWriter();
        AvailabilityAttributeEmitter.EmitSupportedOSPlatformsFromAnnotations(csWriter, null);
        AvailabilityAttributeEmitter.EmitSupportedOSPlatformsFromAnnotations(
            csWriter, Array.Empty<AvailabilityAnnotation>());
        csWriter.Flush();
        Assert.Equal("", stringWriter.ToString());
    }

    [Fact]
    public void EmitCdeclAnnotation_DeprecationOnly_NoSwiftAvailable()
    {
        var sw = new StringWriter();
        var swiftWriter = new SwiftWriter(sw);
        // Unconditional deprecation without platform-specific introduced version
        var annotations = new List<AvailabilityAnnotation>
        {
            new(null, null, null, null, true, false, "Use something else", null)
        };

        WrapperEmitterHelpers.EmitCdeclAnnotation(swiftWriter, "SBW_Test_Symbol", false, annotations);

        var output = sw.ToString();
        // No @available emitted for deprecation-only annotations (no platform/version)
        Assert.DoesNotContain("@available", output);
    }

    // --- Strictest-version collapse for stacked annotations (CSM wrappers) ---

    [Fact]
    public void EmitCdeclAnnotation_SamePlatformTwoVersions_EmitsStrictest()
    {
        // CSM wrappers stack parent + method + per-conformer annotations, which can produce
        // e.g. iOS 13 (HMAC) + iOS 26 (SHA3_256) on the same @_cdecl. The Swift compiler must
        // see the stricter floor so the wrapped call passes availability checking on device SDKs.
        var sw = new StringWriter();
        var swiftWriter = new SwiftWriter(sw);
        var annotations = new List<AvailabilityAnnotation>
        {
            new("iOS", "13.0", null, null, false, false, null, null),
            new("iOS", "26.0", null, null, false, false, null, null),
        };

        WrapperEmitterHelpers.EmitCdeclAnnotation(swiftWriter, "SBW_Test_Symbol", false, annotations);

        var output = sw.ToString();
        Assert.Contains("@available(iOS 26.0, *)", output);
        Assert.DoesNotContain("@available(iOS 13.0, *)", output);
    }

    [Fact]
    public void EmitCdeclAnnotation_MultiPlatformStackedAnnotations_EmitsStrictestPerPlatform()
    {
        var sw = new StringWriter();
        var swiftWriter = new SwiftWriter(sw);
        var annotations = new List<AvailabilityAnnotation>
        {
            new("iOS", "13.0", null, null, false, false, null, null),
            new("iOS", "26.0", null, null, false, false, null, null),
            new("macOS", "10.15", null, null, false, false, null, null),
            new("macOS", "15.0", null, null, false, false, null, null),
        };

        WrapperEmitterHelpers.EmitCdeclAnnotation(swiftWriter, "SBW_Test_Symbol", false, annotations);

        var output = sw.ToString();
        Assert.Contains("@available(iOS 26.0, *)", output);
        Assert.Contains("@available(macOS 15.0, *)", output);
        Assert.DoesNotContain("iOS 13.0", output);
        Assert.DoesNotContain("macOS 10.15", output);
    }

    [Fact]
    public void CollectStrictestAvailabilityKeys_NumericVersionCompare_NotLexicographic()
    {
        // "26.0" > "13.0" numerically but lexicographically "13.0" > "26.0" is false —
        // still, lexicographic compare of single-digit vs two-digit tens can flip (e.g.,
        // "9.0" vs "10.0" — lexicographic says "9.0" > "10.0"). Assert the helper uses
        // component-wise numeric compare so both decade boundaries are respected.
        var annotations = new List<AvailabilityAnnotation>
        {
            new("iOS", "9.0", null, null, false, false, null, null),
            new("iOS", "10.0", null, null, false, false, null, null),
        };
        var keys = WrapperEmitterHelpers.CollectStrictestAvailabilityKeys(annotations);
        Assert.Single(keys);
        Assert.Equal("iOS 10.0", keys[0]);
    }

    [Fact]
    public void CollectStrictestAvailabilityKeys_SkipsEntriesMissingPlatformOrVersion()
    {
        var annotations = new List<AvailabilityAnnotation>
        {
            new(null, "16.0", null, null, false, false, null, null),
            new("iOS", null, null, null, false, false, null, null),
            new("iOS", "16.0", null, null, false, false, null, null),
        };
        var keys = WrapperEmitterHelpers.CollectStrictestAvailabilityKeys(annotations);
        Assert.Single(keys);
        Assert.Equal("iOS 16.0", keys[0]);
    }

    [Fact]
    public void ExplicitCatalystFloor_IsLiftedInSwiftAvailabilityAttributesAndRuntimeGuard()
    {
        // swiftc enforces the iOS floor for -target ...-macabi. The C# attributes and guard
        // must promise that same floor so a Catalyst caller on 17.x cannot reach the weak import.
        var annotations = new List<AvailabilityAnnotation>
        {
            new("iOS", "18.0", null, null, false, false, null, null),
            new("macCatalyst", "17.0", null, null, false, false, null, null),
        };
        var keys = WrapperEmitterHelpers.CollectStrictestAvailabilityKeys(annotations);
        Assert.Contains("macCatalyst 18.0", keys);
        Assert.DoesNotContain("macCatalyst 17.0", keys);
        Assert.Contains("iOS 18.0", keys);

        var (declWriter, declOutput) = CreateWriter();
        AvailabilityAttributeEmitter.EmitAvailabilityAttributes(declWriter, CreateDecl(annotations));
        declWriter.Flush();
        var declaration = declOutput.ToString();
        Assert.Contains("SupportedOSPlatform(\"maccatalyst18.0\")", declaration);
        Assert.DoesNotContain("maccatalyst17.0", declaration);
        Assert.Contains("SupportedOSPlatform(\"ios18.0\")", declaration);

        var (attrWriter, attrOutput) = CreateWriter();
        AvailabilityAttributeEmitter.EmitSupportedOSPlatformsFromAnnotations(attrWriter, annotations);
        attrWriter.Flush();
        var attributes = attrOutput.ToString();
        Assert.Contains("SupportedOSPlatform(\"maccatalyst18.0\")", attributes);
        Assert.DoesNotContain("maccatalyst17.0", attributes);

        var (guardWriter, guardOutput) = CreateWriter();
        AvailabilityAttributeEmitter.EmitRuntimeAvailabilityGuard(guardWriter, annotations, "T.m");
        guardWriter.Flush();
        var guard = guardOutput.ToString();
        Assert.Contains("IsOSPlatformVersionAtLeast(\"maccatalyst\", 18, 0)", guard);
        Assert.DoesNotContain("17", guard);
        Assert.Contains("IsOSPlatformVersionAtLeast(\"ios\", 18, 0)", guard);
    }

    [Fact]
    public void EmitAvailabilityAttributes_AbsentCatalyst_EmitsOnlyIOS()
    {
        // iOS-only API: .NET's ios->maccatalyst inheritance already narrows Catalyst consumers, so
        // no maccatalyst attribute should be invented (mirrors the Swift presence gate).
        var (csWriter, stringWriter) = CreateWriter();
        var decl = CreateDecl(new List<AvailabilityAnnotation>
        {
            new("iOS", "18.0", null, null, false, false, null, null),
        });
        AvailabilityAttributeEmitter.EmitAvailabilityAttributes(csWriter, decl);
        csWriter.Flush();
        var output = stringWriter.ToString();
        Assert.Contains("SupportedOSPlatform(\"ios18.0\")", output);
        Assert.DoesNotContain("maccatalyst", output);
    }

    [Fact]
    public void EmitAvailabilityAttributes_ParentAndChildCatalystMismatch_DedupesOnLiftedFloor()
    {
        // Parent type and child member both gate iOS 18 + macCatalyst 17. Both lift to maccatalyst
        // 18; lifting the parent for the dedup comparison lets the child correctly suppress the
        // repeated (lifted) floor instead of re-emitting a stale low one.
        var (csWriter, stringWriter) = CreateWriter();
        var parentDecl = CreateDecl(new List<AvailabilityAnnotation>
        {
            new("iOS", "18.0", null, null, false, false, null, null),
            new("macCatalyst", "17.0", null, null, false, false, null, null),
        });
        var childDecl = CreateDecl(new List<AvailabilityAnnotation>
        {
            new("iOS", "18.0", null, null, false, false, null, null),
            new("macCatalyst", "17.0", null, null, false, false, null, null),
        });
        AvailabilityAttributeEmitter.EmitAvailabilityAttributes(csWriter, childDecl, parentDecl);
        csWriter.Flush();
        var output = stringWriter.ToString();
        Assert.DoesNotContain("SupportedOSPlatform", output);
    }

    [Fact]
    public void EmitSetterAccessorAvailability_LiftsExplicitCatalystToIOSFloor()
    {
        // Setter is gated iOS 18 + macCatalyst 17 above the property's iOS 16 floor; the accessor
        // attribute must advertise the lifted maccatalyst18.0, not the stale 17.0.
        var (csWriter, stringWriter) = CreateWriter();
        var propertyAvailability = new List<AvailabilityAnnotation>
        {
            new("iOS", "16.0", null, null, false, false, null, null),
        };
        var setterAvailability = new List<AvailabilityAnnotation>
        {
            new("iOS", "18.0", null, null, false, false, null, null),
            new("macCatalyst", "17.0", null, null, false, false, null, null),
        };
        var emitted = AvailabilityAttributeEmitter.EmitSetterAccessorAvailability(
            csWriter, propertyAvailability, setterAvailability);
        csWriter.Flush();
        Assert.True(emitted);
        var output = stringWriter.ToString();
        Assert.Contains("SupportedOSPlatform(\"maccatalyst18.0\")", output);
        Assert.DoesNotContain("maccatalyst17.0", output);
    }

    // --- Runtime OS-version guard (EmitRuntimeAvailabilityGuard) ---
    //
    // [SupportedOSPlatform] is a compile-time CA1416 hint only — it provides NO runtime guard.
    // A Swift symbol whose availability floor exceeds the binary's min-OS is weak-linked and
    // resolves to null on an older OS; the generated @_cdecl wrapper calls it unconditionally
    // and SIGSEGVs (pc=0) — uncatchable by C# try/catch. EmitRuntimeAvailabilityGuard throws a
    // managed PlatformNotSupportedException BEFORE that call. The guard keys on the member's
    // EFFECTIVE floor — its own availability MERGED with every enclosing type's — with NO
    // dedup against the parent: unlike the compile-time attribute (which C# nesting inherits),
    // there is no runtime attribute inheritance, so a member on an OS-gated type must guard the
    // full inherited floor even when it declares no stricter floor of its own. Callers pass the
    // already-merged effective annotations (via MergeAvailabilityFromAncestors).

    [Theory]
    [InlineData("absent")]
    [InlineData("empty")]
    [InlineData("deprecation only")]
    public void RuntimeGuard_RequiresAnIntroducedFloor(string shape)
    {
        IReadOnlyList<AvailabilityAnnotation> annotations = shape switch
        {
            "absent" => null,
            "empty" => Array.Empty<AvailabilityAnnotation>(),
            "deprecation only" => new List<AvailabilityAnnotation>
            {
                new(null, null, null, null, true, false, "Use something else", null)
            },
            _ => throw new ArgumentOutOfRangeException(nameof(shape))
        };
        var (csWriter, stringWriter) = CreateWriter();
        AvailabilityAttributeEmitter.EmitRuntimeAvailabilityGuard(csWriter, annotations, "TestType.member");
        csWriter.Flush();

        Assert.Equal(string.Empty, stringWriter.ToString());
    }

    [Fact]
    public void RuntimeGuard_iOSFloor_EmitsThrowingGuard()
    {
        var (csWriter, stringWriter) = CreateWriter();
        var annotations = new List<AvailabilityAnnotation>
        {
            new("iOS", "26.2", null, null, false, false, null, null)
        };
        AvailabilityAttributeEmitter.EmitRuntimeAvailabilityGuard(
            csWriter, annotations, "AppStore.someApi");
        csWriter.Flush();
        var output = stringWriter.ToString();
        // Fires only when running ON iOS BELOW the 26.2 floor; uses the platform-agnostic APIs.
        Assert.Contains("global::System.OperatingSystem.IsOSPlatform(\"ios\")", output);
        // Negated floor check — the guard throws when NOT at-least the floor.
        Assert.Contains("!global::System.OperatingSystem.IsOSPlatformVersionAtLeast(\"ios\", 26, 2)", output);
        Assert.Contains("throw new global::System.PlatformNotSupportedException(", output);
        // Message names the API and the required floor.
        Assert.Contains("AppStore.someApi", output);
        Assert.Contains("iOS 26.2", output);
    }

    [Fact]
    public void RuntimeGuard_EffectiveParentFloor_EmitsGuard_NoDedup()
    {
        // The CORE fix: a type-gated member with NO stricter floor of its own still inherits the
        // type's floor at runtime, so the merged effective floor (iOS 26.2) MUST emit a guard.
        // The old behavior deduped this against the parent and emitted nothing, leaving a
        // type-gated constructor/static/operator able to reach the weak-linked symbol and crash.
        var (csWriter, stringWriter) = CreateWriter();
        var effective = new List<AvailabilityAnnotation>
        {
            new("iOS", "26.2", null, null, false, false, null, null)
        };
        AvailabilityAttributeEmitter.EmitRuntimeAvailabilityGuard(csWriter, effective, "T.m");
        csWriter.Flush();
        var output = stringWriter.ToString();
        Assert.Contains("!global::System.OperatingSystem.IsOSPlatformVersionAtLeast(\"ios\", 26, 2)", output);
        Assert.Contains("throw new global::System.PlatformNotSupportedException(", output);
    }

    [Fact]
    public void RuntimeGuard_PatchVersionFloor_EmitsAllComponents()
    {
        // A patch-level floor (iOS 17.4.1) must guard on all three components, not round down to
        // 17.4 — otherwise the guard under-fires on 17.4.0 even though the named floor is 17.4.1.
        var (csWriter, stringWriter) = CreateWriter();
        var annotations = new List<AvailabilityAnnotation>
        {
            new("iOS", "17.4.1", null, null, false, false, null, null)
        };
        AvailabilityAttributeEmitter.EmitRuntimeAvailabilityGuard(csWriter, annotations, "T.m");
        csWriter.Flush();
        var output = stringWriter.ToString();
        Assert.Contains("!global::System.OperatingSystem.IsOSPlatformVersionAtLeast(\"ios\", 17, 4, 1)", output);
        Assert.Contains("iOS 17.4.1", output);
    }

    [Fact]
    public void RuntimeGuard_StrictestPerPlatformWins()
    {
        // Stacked annotations (parent + method + conformer) can list the same platform twice;
        // the guard must keep the highest floor so it doesn't under-guard the call site.
        var (csWriter, stringWriter) = CreateWriter();
        var annotations = new List<AvailabilityAnnotation>
        {
            new("iOS", "13.0", null, null, false, false, null, null),
            new("iOS", "26.0", null, null, false, false, null, null),
        };
        AvailabilityAttributeEmitter.EmitRuntimeAvailabilityGuard(csWriter, annotations, "T.m");
        csWriter.Flush();
        var output = stringWriter.ToString();
        Assert.Contains("IsOSPlatformVersionAtLeast(\"ios\", 26, 0)", output);
        Assert.DoesNotContain("13", output);
    }

    [Fact]
    public void RuntimeGuard_MultiPlatform_OrsOneClausePerPlatform()
    {
        var (csWriter, stringWriter) = CreateWriter();
        var annotations = new List<AvailabilityAnnotation>
        {
            new("iOS", "26.0", null, null, false, false, null, null),
            new("macOS", "15.0", null, null, false, false, null, null),
        };
        AvailabilityAttributeEmitter.EmitRuntimeAvailabilityGuard(csWriter, annotations, "T.m");
        csWriter.Flush();
        var output = stringWriter.ToString();
        Assert.Contains("IsOSPlatform(\"ios\")", output);
        Assert.Contains("IsOSPlatform(\"macos\")", output);
        Assert.Contains(" || ", output);
        // Both floors named in the message.
        Assert.Contains("iOS 26.0", output);
        Assert.Contains("macOS 15.0", output);
    }

    [Fact]
    public void RuntimeGuard_DoesNotDedupAgainstParent_UnlikeAttribute()
    {
        // The compile-time [SupportedOSPlatform] attribute dedups against the enclosing type (C#
        // nesting inherits it at compile time), but the runtime guard must NOT — there is no
        // runtime attribute inheritance. For a member whose effective floor is [iOS 26 (== parent),
        // tvOS 26 (member-only)], the attribute drops the parent-covered iOS clause while the guard
        // keeps it. This asserts that intentional divergence.
        var effective = new List<AvailabilityAnnotation>
        {
            new("iOS", "26.0", null, null, false, false, null, null),
            new("tvOS", "26.0", null, null, false, false, null, null),
        };
        var parent = new List<AvailabilityAnnotation>
        {
            new("iOS", "26.0", null, null, false, false, null, null), // iOS covered by parent
        };

        var (attrWriter, attrSw) = CreateWriter();
        AvailabilityAttributeEmitter.EmitSupportedOSPlatformsFromAnnotations(attrWriter, effective, parent);
        attrWriter.Flush();
        var attrOut = attrSw.ToString();

        var (guardWriter, guardSw) = CreateWriter();
        AvailabilityAttributeEmitter.EmitRuntimeAvailabilityGuard(guardWriter, effective, "T.m");
        guardWriter.Flush();
        var guardOut = guardSw.ToString();

        // Attribute dedups the parent-covered iOS floor; the runtime guard does NOT.
        Assert.DoesNotContain("ios26.0", attrOut);
        Assert.Contains("IsOSPlatform(\"ios\")", guardOut);
        // tvOS (member-only) survives on both sides.
        Assert.Contains("tvos26.0", attrOut);
        Assert.Contains("IsOSPlatform(\"tvos\")", guardOut);
    }

    // --- Positive availability condition (BuildIsAvailableCondition) ---
    //
    // The module initializer wraps eager generic registration / metadata warmup of an
    // OS-gated ISwiftObject type in a POSITIVE availability check so launching on a host
    // OS below the type's floor cannot trigger an uncatchable native Mono generic-
    // instantiation abort. BuildIsAvailableCondition is the negation of the runtime guard's
    // below-floor condition: null when the type has no floor (always available → no guard).

    [Fact]
    public void IsAvailableCondition_NoAnnotations_ReturnsNull()
    {
        Assert.Null(AvailabilityAttributeEmitter.BuildIsAvailableCondition(null));
        Assert.Null(AvailabilityAttributeEmitter.BuildIsAvailableCondition(Array.Empty<AvailabilityAnnotation>()));
    }

    [Fact]
    public void IsAvailableCondition_DeprecationOnly_NoFloor_ReturnsNull()
    {
        // No introduced version → no floor to gate → no guard needed (an unconditionally
        // deprecated-but-always-present type must still register eagerly).
        var annotations = new List<AvailabilityAnnotation>
        {
            new(null, null, null, null, true, false, "Use something else", null)
        };
        Assert.Null(AvailabilityAttributeEmitter.BuildIsAvailableCondition(annotations));
    }

    [Fact]
    public void IsAvailableCondition_iOSFloor_NegatesBelowFloorCondition()
    {
        var annotations = new List<AvailabilityAnnotation>
        {
            new("iOS", "99.0", null, null, false, false, null, null)
        };
        var condition = AvailabilityAttributeEmitter.BuildIsAvailableCondition(annotations);
        Assert.NotNull(condition);
        // Positive form: NOT (running on iOS below 99.0).
        Assert.StartsWith("!(", condition);
        Assert.Contains("global::System.OperatingSystem.IsOSPlatform(\"ios\")", condition);
        Assert.Contains("!global::System.OperatingSystem.IsOSPlatformVersionAtLeast(\"ios\", 99, 0)", condition);
    }

    [Fact]
    public void IsAvailableCondition_IsExactNegationOfRuntimeGuardCondition()
    {
        // The positive gate and the throwing member guard must agree on the same floor: the
        // module-init "run only if available" check is exactly the negation of the member
        // guard's "throw if below floor" check, so a type warmed at launch is precisely the
        // set of types whose members would NOT throw on that OS.
        var annotations = new List<AvailabilityAnnotation>
        {
            new("iOS", "26.2", null, null, false, false, null, null),
            new("macOS", "15.0", null, null, false, false, null, null),
        };
        var positive = AvailabilityAttributeEmitter.BuildIsAvailableCondition(annotations);

        var (csWriter, stringWriter) = CreateWriter();
        AvailabilityAttributeEmitter.EmitRuntimeAvailabilityGuard(csWriter, annotations, "T.m");
        csWriter.Flush();
        var guardOutput = stringWriter.ToString();

        Assert.NotNull(positive);
        // Strip the leading "!(" and trailing ")" to recover the below-floor expression and
        // confirm the throwing guard's `if (...)` uses that exact same expression.
        var belowFloor = positive!.Substring(2, positive.Length - 3);
        Assert.Contains($"if ({belowFloor})", guardOutput);
    }
    private static List<AvailabilityAnnotation> Intro(string platform, string version)
        => new() { new(platform, version, null, null, false, false, null, null) };

    [Theory]
    // A requirement introduced after its enclosing type declares a floor the type does not guard.
    [InlineData("iOS", "17.0", "iOS", "16.0", true)]
    // Same floor as the parent: the type's own guard already covers it.
    [InlineData("iOS", "16.0", "iOS", "16.0", false)]
    // Older than the parent: the parent's floor still dominates.
    [InlineData("iOS", "15.0", "iOS", "16.0", false)]
    // A platform the parent says nothing about is a floor the parent cannot be guarding.
    [InlineData("macOS", "14.0", "iOS", "16.0", true)]
    [InlineData(null, null, "iOS", "16.0", false)]
    [InlineData("iOS", "17.0", null, null, true)]
    public void DeclaresStricterFloorThanParent_ComparesMemberFloorAgainstParent(
        string memberPlatform, string memberVersion,
        string parentPlatform, string parentVersion,
        bool expected)
    {
        var parent = CreateDecl(parentPlatform is null ? null : Intro(parentPlatform, parentVersion));
        var member = memberPlatform is null ? null : Intro(memberPlatform, memberVersion);

        Assert.Equal(expected, AvailabilityAttributeEmitter.DeclaresStricterFloorThanParent(member, parent));
    }

    [Fact]
    public void DeclaresStricterFloorThanParent_DeclOverload_AgreesWithAnnotationOverload()
    {
        var parent = CreateDecl(Intro("iOS", "16.0"));
        var member = CreateDecl(Intro("iOS", "17.0"));
        Assert.Equal(
            AvailabilityAttributeEmitter.DeclaresStricterFloorThanParent(
                member.AvailabilityAnnotations, parent),
            AvailabilityAttributeEmitter.DeclaresStricterFloorThanParent(member, parent));
    }

    [Fact]
    public void BuildStricterFloorGuardStatement_ThrowsBelowTheMergedFloorWithActionableMessage()
    {
        var guard = AvailabilityAttributeEmitter.BuildStricterFloorGuardStatement(
            Intro("iOS", "17.0"), CreateDecl(Intro("iOS", "16.0")), "IProto.Newer");

        Assert.NotNull(guard);

        Assert.StartsWith("if (", guard);
        Assert.Contains("throw new global::System.PlatformNotSupportedException(", guard);
        // The thrown floor is the member's, not the enclosing type's.
        Assert.Contains("17", guard);
        Assert.DoesNotContain("16.0", guard);
        Assert.Contains("IProto.Newer", guard);

        Assert.Contains("iOS 17.0", guard);
        // Points at both remedies: an OS version check at the call site, or a higher app minimum.
        Assert.Contains("OperatingSystem.Is", guard);
        Assert.Contains("minimum OS", guard);
    }

    [Theory]
    // Not stricter than the enclosing type -> no redundant guard.
    [InlineData("16.0", false)]
    [InlineData("15.0", false)]
    [InlineData("17.0", true)]
    public void BuildStricterFloorGuardStatement_EmitsOnlyForStricterMembers(
        string memberVersion, bool expectGuard)
    {
        var guard = AvailabilityAttributeEmitter.BuildStricterFloorGuardStatement(
            Intro("iOS", memberVersion), CreateDecl(Intro("iOS", "16.0")), "IProto.Member");
        Assert.Equal(expectGuard, guard != null);
    }

    [Fact]
    public void BuildStricterFloorGuardStatement_MergesParentPlatformsIntoTheThrownFloor()
    {
        // The member raises only iOS; the parent's macOS floor still governs on macOS, so the
        // guard has to test both or a macOS 12 caller walks straight into the native symbol.
        var guard = AvailabilityAttributeEmitter.BuildStricterFloorGuardStatement(
            Intro("iOS", "17.0"),
            CreateDecl(new List<AvailabilityAnnotation>
            {
                new("iOS", "16.0", null, null, false, false, null, null),
                new("macOS", "13.0", null, null, false, false, null, null)
            }),
            "IProto.Newer");

        Assert.NotNull(guard);
        Assert.Contains("17", guard);
        Assert.Contains("13", guard);
    }

    [Theory]
    [InlineData("16.0", false)]
    [InlineData("17.0", true)]
    public void BuildStricterFloorGuardPrefix_IndentsTheBodyOnlyWhenAGuardIsNeeded(string memberVersion, bool guarded)
    {
        var member = Intro("iOS", memberVersion);
        var parent = CreateDecl(Intro("iOS", "16.0"));
        const string QualifiedName = "IProto.Member";
        const string Indent = "    ";
        var expected = guarded
            ? AvailabilityAttributeEmitter.BuildStricterFloorGuardStatement(member, parent, QualifiedName) + "\n" + Indent
            : string.Empty;

        Assert.Equal(expected, AvailabilityAttributeEmitter.BuildStricterFloorGuardPrefix(
            member, parent, QualifiedName, Indent));
    }

    [Theory]
    // Setter introduced after the property -> the set accessor needs its own floor.
    [InlineData("16.0", "17.0", true)]
    // Setter list equal to the property's -> nothing extra to say on the accessor.
    [InlineData("16.0", "16.0", false)]
    // A setter list that is LOOSER than the property never widens the property's floor.
    [InlineData("17.0", "16.0", false)]
    [InlineData("16.0", null, false)]
    public void SetterFloorIsStricterThanProperty_ComparesSetterFloorAgainstProperty(
        string propertyVersion, string setterVersion, bool expected)
    {
        Assert.Equal(
            expected,
            AvailabilityAttributeEmitter.SetterFloorIsStricterThanProperty(
                Intro("iOS", propertyVersion), setterVersion is null ? null : Intro("iOS", setterVersion)));
    }

    // A list can name a platform twice (a declared floor beside an inferred one); each side's floor
    // there is its strictest entry, whatever the order.
    [Theory]
    [InlineData(new[] { "27.2", "17.0" }, new[] { "17.4" }, null)]
    [InlineData(new[] { "17.0", "27.2" }, new[] { "17.4" }, null)]
    [InlineData(new[] { "17.0" }, new[] { "17.4", "27.2" }, "ios27.2")]
    [InlineData(new[] { "17.0" }, new[] { "27.2", "17.4" }, "ios27.2")]
    public void SetterAccessorAvailability_ComparesEachSidesStrictestFloorPerPlatform(
        string[] propertyVersions, string[] setterVersions, string expected)
    {
        var property = propertyVersions.Select(v => Intro("iOS", v)[0]).ToList();
        var setter = setterVersions.Select(v => Intro("iOS", v)[0]).ToList();
        var (csWriter, stringWriter) = CreateWriter();

        var emitted = AvailabilityAttributeEmitter.EmitSetterAccessorAvailability(csWriter, property, setter);
        csWriter.Flush();

        Assert.Equal(expected is not null, emitted);
        Assert.Equal(expected is not null, AvailabilityAttributeEmitter.SetterFloorIsStricterThanProperty(property, setter));
        var attributes = stringWriter.ToString().Split('\n').Where(l => l.Contains("SupportedOSPlatform")).ToList();
        if (expected is null)
            Assert.Empty(attributes);
        else
            Assert.Contains($"SupportedOSPlatform(\"{expected}\")", Assert.Single(attributes));
    }
}
