// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// A member that moves a parameterized protocol existential (<c>any Requestable&lt;Value, Failure&gt;</c>)
/// through its wrapper instantiates that existential's metadata, which Swift only provides from
/// iOS 16 / macOS 13 / tvOS 16 / watchOS 9. These tests cover which signatures carry such a type and
/// how the floor lands on the member so the Swift wrapper, the C# platform attributes and the protocol
/// witness guard all read the same answer.
/// </summary>
public class ParameterizedExistentialFloorTests
{
    private const string Module = "TestModule";

    private static TypeDatabase Db()
    {
        var db = new TypeDatabase();
        var module = new ModuleTypeDatabase(Module, $"/tmp/{Module}.dylib");
        void Register(string name, TypeRecordKind kind, TypeRecordFlags flags = TypeRecordFlags.None)
        {
            var swiftName = SwiftTypeName.FromModuleQualifiedName($"{Module}.{name}");
            module.RegisterType(swiftName, new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName(Module, name),
                SwiftTypeName = swiftName,
                MetadataAccessor = string.Empty,
                Flags = flags,
                Kind = kind,
            });
        }
        Register("Requestable", TypeRecordKind.Protocol, TypeRecordFlags.HasAssociatedTypes);
        Register("Box", TypeRecordKind.Struct);
        db.AddModuleDatabase(module);
        return db;
    }

    private static TypeSpec Spec(string text) => TypeSpecParser.Parse(text)!;

    private static AvailabilityAnnotation Ann(string platform, string? introduced, bool unavailable = false) =>
        new(platform, introduced, null, null, false, unavailable, null, null);

    private static ModuleDecl ModuleWith(params BaseDecl[] members)
    {
        var module = new ModuleDecl
        {
            Name = Module,
            Properties = new List<PropertyDecl>(),
            Methods = new List<MethodDecl>(),
            Types = new List<TypeDecl>(),
            Dependencies = new List<string>(),
            Protocols = new List<ProtocolDecl>(),
            ParentDecl = null,
            ModuleDecl = null,
        };
        foreach (var member in members)
        {
            switch (member)
            {
                case MethodDecl method: module.Methods.Add(method); break;
                case PropertyDecl property: module.Properties.Add(property); break;
                case ProtocolDecl protocol: module.Protocols.Add(protocol); break;
                case TypeDecl type: module.Types.Add(type); break;
            }
        }
        return module;
    }

    private static string? Introduced(BaseDecl decl, string platform) =>
        decl.AvailabilityAnnotations?.FirstOrDefault(a => a.Platform == platform)?.IntroducedVersion;

    // --- Which signatures carry the type ---

    [Theory]
    [InlineData("any TestModule.Requestable<Swift.Int, Swift.String>")]
    [InlineData("TestModule.Requestable<Swift.Int, Swift.String>")]
    [InlineData("Swift.Optional<any TestModule.Requestable<Swift.Int, Swift.String>>")]
    [InlineData("Swift.Array<any TestModule.Requestable<Swift.Int, Swift.String>>")]
    [InlineData("(Swift.Int, any TestModule.Requestable<Swift.Int, Swift.String>)")]
    [InlineData("(any TestModule.Requestable<Swift.Int, Swift.String>) -> Swift.Void")]
    [InlineData("() -> any TestModule.Requestable<Swift.Int, Swift.String>")]
    public void SignatureNamingParameterizedExistential_IsDetected(string type)
    {
        Assert.True(ParameterizedExistentialFloor.ContainsParameterizedExistential(Spec(type), Db()));
    }

    [Theory]
    [InlineData("any TestModule.Requestable")]
    [InlineData("TestModule.Box<Swift.Int>")]
    [InlineData("Swift.Array<any Swift.Error>")]
    [InlineData("Swift.Dictionary<Swift.String, Swift.Int>")]
    [InlineData("Swift.Array<T>")]
    public void SignatureWithoutParameterizedExistential_IsNotDetected(string type)
    {
        Assert.False(ParameterizedExistentialFloor.ContainsParameterizedExistential(Spec(type), Db()));
    }

    [Fact]
    public void OpaqueResultOfParameterizedProtocol_IsNotDetected()
    {
        var opaque = new ProtocolListTypeSpec(
            [(NamedTypeSpec)Spec("TestModule.Requestable<Swift.Int, Swift.String>")]) { IsOpaque = true };

        Assert.False(ParameterizedExistentialFloor.ContainsParameterizedExistential(opaque, Db()));
    }

    // --- How the floor lands ---

    [Fact]
    public void EnclosingTypeFloorAboveRuntimeSupport_AddsNothing()
    {
        var method = TestDecls.Method("fetch", returnType: Spec("any TestModule.Requestable<Swift.Int, Swift.String>"));
        var protocol = TestDecls.Protocol("Client", method);
        method.ParentDecl = protocol;
        protocol.AvailabilityAnnotations =
            [Ann("iOS", "16.0"), Ann("macOS", "13.0"), Ann("tvOS", "16.0"), Ann("watchOS", "9.0")];

        var raised = ParameterizedExistentialFloor.Apply(ModuleWith(protocol), Db());

        Assert.Equal(0, raised);
        Assert.Null(method.AvailabilityAnnotations);
    }

    [Fact]
    public void Apply_FloorsEverySignaturePositionAndPreservesExistingAvailability()
    {
        var existential = Spec("any TestModule.Requestable<Swift.Int, Swift.String>");
        var result = TestDecls.Method("fetch", returnType: existential);
        var parameter = TestDecls.Method("run", parameters: [TestDecls.Param("request", existential)]);
        var higher = TestDecls.Method("fetchLater", returnType: existential);
        higher.AvailabilityAnnotations = [Ann("iOS", "17.0")];
        var lower = TestDecls.Method("fetchEarlier", returnType: existential);
        lower.AvailabilityAnnotations = [Ann("iOS", "15.0")];
        var unavailable = TestDecls.Method("fetchExceptWatch", returnType: existential);
        unavailable.AvailabilityAnnotations = [Ann("watchOS", null, unavailable: true)];
        var untouched = TestDecls.Method("count", returnType: Spec("Swift.Int"));

        var property = TestDecls.Property("pending", existential, hasSetter: true);
        var separateSetter = TestDecls.Property("staged", existential, hasSetter: true);
        separateSetter.SetterAvailabilityAnnotations = [Ann("iOS", "15.4")];

        var getter = TestDecls.Method("subscript_get", returnType: Spec("Swift.Int"));
        var subscript = new SubscriptDecl
        {
            Name = "subscript",
            MangledName = "$s10TestModule6ClientPyS2icig",
            ParentDecl = null,
            ModuleDecl = null,
            ReturnTypeSpec = Spec("Swift.Int"),
            IndexParameters = [TestDecls.Param("request", existential)],
            Accessors = [new GetAccessorDecl { Method = getter }],
            IsStatic = false,
        };
        var client = TestDecls.Protocol("Client", property, subscript);
        property.ParentDecl = client;
        subscript.ParentDecl = client;

        var module = ModuleWith(result, parameter, higher, lower, unavailable, untouched, separateSetter, client);
        Assert.Equal(8, ParameterizedExistentialFloor.Apply(module, Db()));

        Assert.Equal(new (string? Platform, string? Version, bool RuntimeFloor)[]
        {
            ("iOS", "16.0", true), ("macOS", "13.0", true), ("tvOS", "16.0", true), ("watchOS", "9.0", true),
        }, result.AvailabilityAnnotations!.OrderBy(item => item.Platform, StringComparer.Ordinal)
            .Select(item => (item.Platform, item.IntroducedVersion, item.IsRuntimeSupportFloor)));
        Assert.Equal("16.0", Introduced(parameter, "iOS"));
        Assert.Null(untouched.AvailabilityAnnotations);

        var ios = Assert.Single(higher.AvailabilityAnnotations!, item => item.Platform == "iOS");
        Assert.Equal("17.0", ios.IntroducedVersion);
        Assert.False(ios.IsRuntimeSupportFloor);
        Assert.Equal("13.0", Introduced(higher, "macOS"));
        var effective = AvailabilityHelpers.MergeAvailabilityFromAncestors(lower.AvailabilityAnnotations, null);
        Assert.Equal(new Version(16, 0), effective!.Where(a => a.Platform == "iOS" && a.IntroducedVersion is not null)
            .Max(a => new Version(a.IntroducedVersion!)));
        Assert.Null(Introduced(unavailable, "watchOS"));
        Assert.Equal("16.0", Introduced(unavailable, "iOS"));

        Assert.Equal("16.0", Introduced(property, "iOS"));
        foreach (var accessor in property.Accessors)
            Assert.True(Introduced(accessor.Method, "iOS") == "16.0", $"pending: {accessor.Method.Name} must have the iOS floor");
        Assert.Contains(separateSetter.SetterAvailabilityAnnotations!,
            item => item.Platform == "iOS" && item.IntroducedVersion == "16.0" && item.IsRuntimeSupportFloor);
        Assert.Equal("16.0", Introduced(subscript, "iOS"));
        Assert.Equal("16.0", Introduced(getter, "iOS"));
    }
}
