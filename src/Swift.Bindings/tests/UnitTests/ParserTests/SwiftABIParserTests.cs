// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using System.Reflection;
using BindingsGeneration.Demangling;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json;
using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// Tests for SwiftABIParser parsing functionality.
/// </summary>
public class SwiftABIParserTests
{
    #region TryGetModuleFromSwiftUsr Tests

    // The USR records the type's REAL defining module. For @_originallyDefinedIn symbols
    // (e.g. RealityFoundation's HasTransform, whose mangled name carries the original
    // RealityKit module) the USR is the authoritative module source. Used to correct
    // inherited-protocol references away from the unbound original module (CS0246).
    [Theory]
    [InlineData("s:17RealityFoundation12HasTransformP", "RealityFoundation")] // protocol USR
    [InlineData("s:17RealityFoundation6EntityC", "RealityFoundation")]        // class USR
    [InlineData("s:10Foundation13LocalizedErrorP", "Foundation")]             // cross-framework
    [InlineData("s:5MyMod5OuterV5InnerP", "MyMod")]                           // nested → first segment
    public void TryGetModuleFromSwiftUsr_LengthPrefixed_ReturnsModule(string usr, string expected)
    {
        Assert.True(SwiftABIParser.TryGetModuleFromSwiftUsr(usr, out var module));
        Assert.Equal(expected, module);
    }

    [Theory]
    [InlineData("s:s9EscapableP")]   // stdlib short form — no length prefix
    [InlineData("s:s8CopyableP")]    // stdlib short form
    [InlineData("c:objc(pl)NSCoding")] // ObjC USR — not Swift
    [InlineData("")]                  // empty
    [InlineData("s:")]                // truncated
    [InlineData("s:99RealityFoundation")] // length overruns string
    public void TryGetModuleFromSwiftUsr_NonLengthPrefixedOrInvalid_ReturnsFalse(string usr)
    {
        Assert.False(SwiftABIParser.TryGetModuleFromSwiftUsr(usr, out var module));
        Assert.Null(module);
    }

    #endregion


    #region HasVariadicElement Tests

    [Fact]
    public void HasVariadicElement_VariadicStringParam_ReturnsTrue()
    {
        // Swift `func foo(_ args: String...)` demangles as Array<String> with inner IsVariadic=true
        var innerType = new NamedTypeSpec("Swift.String") { IsVariadic = true };
        var arrayType = new NamedTypeSpec("Swift.Array");
        arrayType.GenericParameters.Add(innerType);

        var paramTuple = new TupleTypeSpec(new TypeSpec[] { arrayType });
        Assert.True(SwiftABIParser.HasVariadicElement(paramTuple));
    }

    [Fact]
    public void HasVariadicElement_RegularArrayParam_ReturnsFalse()
    {
        // Regular Array<String> parameter (not variadic) — inner type does NOT have IsVariadic
        var innerType = new NamedTypeSpec("Swift.String");
        var arrayType = new NamedTypeSpec("Swift.Array");
        arrayType.GenericParameters.Add(innerType);

        var paramTuple = new TupleTypeSpec(new TypeSpec[] { arrayType });
        Assert.False(SwiftABIParser.HasVariadicElement(paramTuple));
    }

    [Fact]
    public void HasVariadicElement_MixedParams_VariadicAndNon_ReturnsTrue()
    {
        // func foo(_ prefixes: String..., caseSensitive: Bool)
        // Demangled: (Array<String{IsVariadic}>, Bool)
        var innerType = new NamedTypeSpec("Swift.String") { IsVariadic = true };
        var arrayType = new NamedTypeSpec("Swift.Array");
        arrayType.GenericParameters.Add(innerType);
        var boolType = new NamedTypeSpec("Swift.Bool");

        var paramTuple = new TupleTypeSpec(new TypeSpec[] { arrayType, boolType });
        Assert.True(SwiftABIParser.HasVariadicElement(paramTuple));
    }

    [Fact]
    public void HasVariadicElement_EmptyParamList_ReturnsFalse()
    {
        var paramTuple = new TupleTypeSpec();
        Assert.False(SwiftABIParser.HasVariadicElement(paramTuple));
    }

    [Fact]
    public void HasVariadicElement_VariadicProtocolParam_ReturnsTrue()
    {
        // func buildBlock(_ disposables: Disposable...) — demangled as Array<Disposable{IsVariadic}>
        var innerType = new NamedTypeSpec("ReactiveStreams.Disposable") { IsVariadic = true };
        var arrayType = new NamedTypeSpec("Swift.Array");
        arrayType.GenericParameters.Add(innerType);

        var paramTuple = new TupleTypeSpec(new TypeSpec[] { arrayType });
        Assert.True(SwiftABIParser.HasVariadicElement(paramTuple));
    }

    [Fact]
    public void HasVariadicElement_ArrayNameWithoutModule_ReturnsTrue()
    {
        // Some demangling contexts use "Array" without "Swift." prefix
        var innerType = new NamedTypeSpec("Swift.Int") { IsVariadic = true };
        var arrayType = new NamedTypeSpec("Array");
        arrayType.GenericParameters.Add(innerType);

        var paramTuple = new TupleTypeSpec(new TypeSpec[] { arrayType });
        Assert.True(SwiftABIParser.HasVariadicElement(paramTuple));
    }

    #endregion

    #region B2: Tuple Label Parsing for Enum Associated Values

    /// <summary>
    /// Verifies that TypeSpecParser.Parse() on a labeled tuple printedName
    /// (as found in ABI JSON Tuple nodes) produces a TupleTypeSpec with
    /// TypeLabel set on each element. This is the core mechanism of B2.
    /// </summary>
    [Fact]
    public void TuplePrintedName_LabeledElements_PreservesLabels()
    {
        // Real ABI JSON pattern: "(width: Swift.Double, height: Swift.Double)"
        var parsed = TypeSpecParser.Parse("(width: Swift.Double, height: Swift.Double)");
        var tuple = Assert.IsType<TupleTypeSpec>(parsed);

        Assert.Equal(2, tuple.Elements.Count);

        var width = Assert.IsType<NamedTypeSpec>(tuple.Elements[0]);
        Assert.Equal("width", width.TypeLabel);
        Assert.Equal("Swift.Double", width.Name);

        var height = Assert.IsType<NamedTypeSpec>(tuple.Elements[1]);
        Assert.Equal("height", height.TypeLabel);
        Assert.Equal("Swift.Double", height.Name);
    }

    /// <summary>
    /// Unlabeled tuples produce elements with null TypeLabel.
    /// These fall back to value{i} naming in the emitter.
    /// </summary>
    [Fact]
    public void TuplePrintedName_UnlabeledElements_TypeLabelIsNull()
    {
        var parsed = TypeSpecParser.Parse("(Swift.String, Swift.Int)");
        var tuple = Assert.IsType<TupleTypeSpec>(parsed);

        Assert.Equal(2, tuple.Elements.Count);
        Assert.Null(tuple.Elements[0].TypeLabel);
        Assert.Null(tuple.Elements[1].TypeLabel);
    }

    /// <summary>
    /// Single-element tuples are unwrapped by TypeSpecParser to a NamedTypeSpec.
    /// The label is preserved on the unwrapped element.
    /// </summary>
    [Fact]
    public void TuplePrintedName_SingleLabeledElement_UnwrapsWithLabel()
    {
        // ABI pattern: "(radius: Swift.Double)" → single-element, unwrapped
        var parsed = TypeSpecParser.Parse("(radius: Swift.Double)");

        // TypeSpecParser unwraps single-element tuples
        var named = Assert.IsType<NamedTypeSpec>(parsed);
        Assert.Equal("radius", named.TypeLabel);
        Assert.Equal("Swift.Double", named.Name);
    }

    /// <summary>
    /// Complex types inside labeled tuples: arrays, optionals, any Protocol.
    /// Verifies TypeSpecParser handles the full range of ABI printedName patterns.
    /// </summary>
    [Theory]
    [InlineData("(acceptableContentTypes: [Swift.String], responseContentType: Swift.String)",
        "acceptableContentTypes", "responseContentType")]
    [InlineData("(error: (any Swift.Error)?)",
        "error", null)]  // single-element, unwrapped
    [InlineData("(key: Swift.String, value: Swift.Int)",
        "key", "value")]
    public void TuplePrintedName_ComplexTypes_PreservesLabels(
        string printedName, string expectedLabel0, string? expectedLabel1)
    {
        var parsed = TypeSpecParser.Parse(printedName);

        if (expectedLabel1 != null)
        {
            // Multi-element tuple
            var tuple = Assert.IsType<TupleTypeSpec>(parsed);
            Assert.Equal(expectedLabel0, tuple.Elements[0].TypeLabel);
            Assert.Equal(expectedLabel1, tuple.Elements[1].TypeLabel);
        }
        else
        {
            // Single-element → unwrapped
            Assert.NotNull(parsed);
            Assert.Equal(expectedLabel0, parsed!.TypeLabel);
        }
    }

    [Theory]
    [InlineData("(width: Swift.Double, Swift.String)", "w", "height", "width", "height")]
    [InlineData("(", null, null, null, null)]
    public void ParseModule_EnumTupleLabels_PreferAbiAndFallBackToInterface(
        string tupleText, string? interfaceWidth, string? interfaceHeight,
        string? expectedWidth, string? expectedHeight)
    {
        var tuple = AbiNode("TypeNominal", "Tuple", printedName: tupleText,
            children: [AbiNode("TypeNominal", "Double", printedName: "Swift.Double"),
                       AbiNode("TypeNominal", "String", printedName: "Swift.String")]);
        var payload = AbiNode("TypeFunc", "",
            children: [AbiNode("TypeNominal", "Payload", printedName: "TestModule.Payload"), tuple]);
        var enumCase = AbiNode("Var", "pair", "EnumElement", "$s10TestModule7PayloadO4pairyACSd_SStcACmF",
            children: [AbiNode("TypeFunc", "", children: [payload, AbiNode("TypeNominal", "Payload.Type")])]);
        var enumNode = AbiNode("TypeDecl", "Payload", "Enum", "$s10TestModule7PayloadO", children: [enumCase]);
        var facts = SwiftInterfaceFacts.Empty with
        {
            EnumCaseLabels = new() { ["Payload.pair"] = [interfaceWidth, interfaceHeight] }
        };

        var declaration = Assert.IsType<EnumDecl>(Assert.Single(ParseTypes(facts, enumNode)));
        var parsedCase = Assert.Single(declaration.Cases);
        Assert.Collection(parsedCase.AssociatedValues,
            width => Assert.Equal(("Swift.Double", expectedWidth), (Assert.IsType<NamedTypeSpec>(width).Name, width.TypeLabel)),
            height => Assert.Equal(("Swift.String", expectedHeight), (Assert.IsType<NamedTypeSpec>(height).Name, height.TypeLabel)));
    }

    #endregion

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void ParseModule_ImplicitOverridingConstructor_FollowsInitializerInheritance(
        bool inheritsConvenienceInitializers, bool expectedInternal)
    {
        var constructor = AbiNode("Constructor", "init", "Constructor", "$s10TestModule4NodeCACycfc", "init()",
            [AbiNode("TypeNominal", "Node", printedName: "TestModule.Node")]);
        constructor.@implicit = true;
        constructor.overriding = true;
        var owner = AbiNode("TypeDecl", "Node", "Class", "$s10TestModule4NodeC", children: [constructor]);
        owner.inheritsConvenienceInitializers = inheritsConvenienceInitializers;

        var declaration = Assert.IsType<ClassDecl>(Assert.Single(ParseTypes(SwiftInterfaceFacts.Empty, owner)));
        var parsedConstructor = Assert.Single(declaration.Methods);
        Assert.True(parsedConstructor.IsImplicit && parsedConstructor.IsOverride && parsedConstructor.IsConstructor);
        Assert.Equal(expectedInternal, parsedConstructor.IsModuleInternal);
    }

    [Fact]
    public void ParseModule_GenericAndOrdinaryStructs_ExposeGenericStatus()
    {
        var box = AbiNode("TypeDecl", "Box", "Struct", "$s10TestModule3BoxV");
        box.GenericSig = "<τ_0_0>";
        box.sugared_genericSig = "<T>";
        var point = AbiNode("TypeDecl", "Point", "Struct", "$s10TestModule5PointV");

        var declarations = ParseTypes(SwiftInterfaceFacts.Empty, box, point).ToDictionary(x => x.Name);
        var parsedBox = Assert.IsType<StructDecl>(declarations["Box"]);
        Assert.True(parsedBox.IsGeneric);
        Assert.Equal("T", Assert.Single(parsedBox.GenericParameters).SugaredTypeName);
        Assert.False(Assert.IsType<StructDecl>(declarations["Point"]).IsGeneric);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ParseModule_UnparsedProtocolMember_OnlyCountsWhenRequired(bool unparsedMemberIsRequired)
    {
        var requirement = AbiNode("Function", "run", "Func", "$s10TestModule4TaskP3runSiyF", "run()",
            [AbiNode("TypeNominal", "Int", printedName: "Swift.Int")]);
        requirement.protocolReq = true;
        var unparsedMember = AbiNode("Var", "unmodelled", "Var", "$s10TestModule4TaskP10unmodelledSivp");
        unparsedMember.protocolReq = unparsedMemberIsRequired;
        var node = AbiNode("TypeDecl", "Task", "Protocol", "$s10TestModule4TaskP",
            children: [requirement, unparsedMember]);

        var protocol = Assert.IsType<ProtocolDecl>(Assert.Single(ParseTypes(SwiftInterfaceFacts.Empty, node)));
        Assert.True(Assert.Single(protocol.Methods, method => method.Name == "run").IsProtocolRequirement);
        Assert.Empty(protocol.Properties);
        Assert.Equal(unparsedMemberIsRequired, protocol.HasMissingRequirements);
    }

    private static List<TypeDecl> ParseTypes(SwiftInterfaceFacts facts, params Node[] children)
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, JsonConvert.SerializeObject(new ABIRootNode
            {
                ABIRoot = new RootNode { Kind = "Root", Name = "Root", PrintedName = "Root", Children = children }
            }));
            var demangling = (DemanglingResults)typeof(DemanglingResults)
                .GetConstructor(BindingFlags.NonPublic | BindingFlags.Instance, null,
                    [typeof(IReduction[]), typeof(HashSet<string>)], null)!
                .Invoke([Array.Empty<IReduction>(), null]);
            var parser = new SwiftABIParser(path, new TypeDatabase(), demangling, NullLogger.Instance, facts);
            return parser.ParseModule().ModuleDecl.Types;
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static Node AbiNode(string kind, string name, string declKind = "", string mangledName = "",
        string? printedName = null, Node[]? children = null) => new()
    {
        Kind = kind, Name = name, DeclKind = declKind, MangledName = mangledName,
        PrintedName = printedName ?? name, ModuleName = "TestModule",
        DeclAttributes = [], @static = false, IsInternal = false,
        GenericSig = null, sugared_genericSig = null, throwing = false,
        AccessorKind = null, EnumRawTypeName = null, paramValueOwnership = null, hasDefaultArg = null,
        Children = children ?? [], Conformances = [], Accessors = []
    };

    #region Setter Availability Merging Tests

    /// <summary>
    /// When the setter accessor declares a tighter introduced version than the property
    /// (e.g. WorkoutKit.PowerThresholdAlert.metric: getter iOS 17.0, setter iOS 17.4),
    /// the merged list must override the property's version for that platform while
    /// keeping other platforms intact. This is what drives both the Swift wrapper's
    /// stricter @available emission and the C# accessor-level [SupportedOSPlatform].
    /// </summary>
    [Fact]
    public void MergeAccessorAvailability_SetterTighterThanProperty_OverridesPlatform()
    {
        var propertyAvail = new List<AvailabilityAnnotation>
        {
            new("iOS", "17.0", null, null, false, false, null, null),
            new("watchOS", "10.0", null, null, false, false, null, null),
        };
        var setterAvail = new List<AvailabilityAnnotation>
        {
            new("iOS", "17.4", null, null, false, false, null, null),
            new("watchOS", "10.4", null, null, false, false, null, null),
        };

        var merged = SwiftABIParser.MergeAccessorAvailability(propertyAvail, setterAvail);

        Assert.NotNull(merged);
        var iOS = Assert.Single(merged!, a => a.Platform == "iOS");
        Assert.Equal("17.4", iOS.IntroducedVersion);
        var watchOS = Assert.Single(merged!, a => a.Platform == "watchOS");
        Assert.Equal("10.4", watchOS.IntroducedVersion);
    }

    [Fact]
    public void MergeAccessorAvailability_SetterPartialPlatformSet_KeepsPropertyForOthers()
    {
        // Setter only tightens iOS; tvOS stays at the property-level version.
        var propertyAvail = new List<AvailabilityAnnotation>
        {
            new("iOS", "17.0", null, null, false, false, null, null),
            new("tvOS", "17.0", null, null, false, false, null, null),
        };
        var setterAvail = new List<AvailabilityAnnotation>
        {
            new("iOS", "17.4", null, null, false, false, null, null),
        };

        var merged = SwiftABIParser.MergeAccessorAvailability(propertyAvail, setterAvail);

        Assert.NotNull(merged);
        var iOS = Assert.Single(merged!, a => a.Platform == "iOS");
        Assert.Equal("17.4", iOS.IntroducedVersion);
        var tvOS = Assert.Single(merged!, a => a.Platform == "tvOS");
        Assert.Equal("17.0", tvOS.IntroducedVersion);
    }

    [Fact]
    public void MergeAccessorAvailability_NoAccessorAnnotations_ReturnsPropertyAvailability()
    {
        var propertyAvail = new List<AvailabilityAnnotation>
        {
            new("iOS", "17.0", null, null, false, false, null, null),
        };

        var merged = SwiftABIParser.MergeAccessorAvailability(propertyAvail, accessorAvailability: null);

        Assert.NotNull(merged);
        var iOS = Assert.Single(merged!, a => a.Platform == "iOS");
        Assert.Equal("17.0", iOS.IntroducedVersion);
    }

    [Fact]
    public void MergeAccessorAvailability_BothNull_ReturnsNull()
    {
        Assert.Null(SwiftABIParser.MergeAccessorAvailability(propertyAvailability: null, accessorAvailability: null));
    }

    [Fact]
    public void MergeAccessorAvailability_PreservesNonPlatformPassthroughs()
    {
        // Unconditional `@available(*, deprecated)` has Platform==null and should
        // pass through to the merged result alongside platform-specific entries.
        var passthrough = new AvailabilityAnnotation(
            Platform: null, IntroducedVersion: null, DeprecatedVersion: null,
            ObsoletedVersion: null, IsUnconditionallyDeprecated: true,
            IsUnconditionallyUnavailable: false, Message: "gone", Renamed: null);
        var propertyAvail = new List<AvailabilityAnnotation>
        {
            new("iOS", "17.0", null, null, false, false, null, null),
            passthrough,
        };
        var setterAvail = new List<AvailabilityAnnotation>
        {
            new("iOS", "17.4", null, null, false, false, null, null),
        };

        var merged = SwiftABIParser.MergeAccessorAvailability(propertyAvail, setterAvail);

        Assert.NotNull(merged);
        Assert.Contains(merged!, a => a.IsUnconditionallyDeprecated && a.Message == "gone");
        var iOS = Assert.Single(merged!, a => a.Platform == "iOS");
        Assert.Equal("17.4", iOS.IntroducedVersion);
    }

    /// <summary>
    /// An ABI accessor node carries introduced versions and nothing else — there is no
    /// per-accessor deprecation, obsoletion or message to read. So the accessor override must
    /// be field-scoped: the introduced version moves to the accessor's, every other field on
    /// that platform stays the property's. Replacing the whole record instead makes a setter
    /// that silently loses the property's deprecation/obsoletion while the getter keeps it —
    /// the consumer then sees no [ObsoletedOSPlatform] and no message on the one accessor.
    /// </summary>
    [Theory]
    // Deprecation (and its message) survives an accessor that only tightens the intro.
    [InlineData("18.0", null, "use the async form")]
    // Obsoletion survives.
    [InlineData(null, "19.0", null)]
    // Both, plus a message.
    [InlineData("18.0", "19.0", "gone in 19")]
    public void MergeAccessorAvailability_AccessorOverridesIntroducedOnly_KeepsPropertyDeprecationFields(
        string? deprecated, string? obsoleted, string? message)
    {
        var propertyAvail = new List<AvailabilityAnnotation>
        {
            new("iOS", "16.0", deprecated, obsoleted, false, false, message, "replacement"),
        };
        var setterAvail = new List<AvailabilityAnnotation>
        {
            new("iOS", "17.0", null, null, false, false, null, null),
        };

        var merged = SwiftABIParser.MergeAccessorAvailability(propertyAvail, setterAvail);

        var iOS = Assert.Single(merged!, a => a.Platform == "iOS");
        Assert.Equal("17.0", iOS.IntroducedVersion);
        Assert.Equal(deprecated, iOS.DeprecatedVersion);
        Assert.Equal(obsoleted, iOS.ObsoletedVersion);
        Assert.Equal(message, iOS.Message);
        Assert.Equal("replacement", iOS.Renamed);
    }

    [Fact]
    public void MergeAccessorAvailability_PlatformOnlyThePropertyDeclares_KeepsEveryField()
    {
        // The accessor tightens iOS alone; the property's tvOS record — deprecation, message
        // and all — must arrive untouched, not just its introduced version.
        var propertyAvail = new List<AvailabilityAnnotation>
        {
            new("iOS", "16.0", null, null, false, false, null, null),
            new("tvOS", "16.0", "18.0", "19.0", false, false, "tv message", null),
        };
        var setterAvail = new List<AvailabilityAnnotation>
        {
            new("iOS", "17.0", null, null, false, false, null, null),
        };

        var merged = SwiftABIParser.MergeAccessorAvailability(propertyAvail, setterAvail);

        var tvOS = Assert.Single(merged!, a => a.Platform == "tvOS");
        Assert.Equal("16.0", tvOS.IntroducedVersion);
        Assert.Equal("18.0", tvOS.DeprecatedVersion);
        Assert.Equal("19.0", tvOS.ObsoletedVersion);
        Assert.Equal("tv message", tvOS.Message);
    }

    [Fact]
    public void MergeAccessorAvailability_PlatformOnlyTheAccessorDeclares_IsCarriedThrough()
    {
        // No property record to inherit from: the accessor's own entry is the whole answer.
        var setterAvail = new List<AvailabilityAnnotation>
        {
            new("watchOS", "10.0", null, null, false, false, null, null),
        };

        var merged = SwiftABIParser.MergeAccessorAvailability(
            new List<AvailabilityAnnotation> { new("iOS", "16.0", null, null, false, false, null, null) },
            setterAvail);

        var watchOS = Assert.Single(merged!, a => a.Platform == "watchOS");
        Assert.Equal("10.0", watchOS.IntroducedVersion);
    }

    #endregion
}
