// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable annotations

using System.Xml.Linq;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BindingsGeneration.Tests
{
    public class ModuleDatabaseEmitterTests
    {
        [Fact]
        public async Task Emit_MixedTypeRecords_PreservesEachRecordsIdentityAndFlags()
        {
            var module = new ModuleTypeDatabase("Shapes", "/fake/Shapes.dylib");
            var widget = MakeRecord("Widget", "Widget", TypeRecordKind.Struct, TypeRecordFlags.Frozen);
            var manager = MakeRecord("Manager", "Manager", TypeRecordKind.Class,
                TypeRecordFlags.RequiresMemoryManagement | TypeRecordFlags.ObjCBridged);
            var color = MakeRecord("Color", "Color", TypeRecordKind.Enum,
                TypeRecordFlags.Frozen | TypeRecordFlags.SimpleEnum) with { RawValueTypeName = "Int" };
            var options = MakeRecord("Flags", "Flags", TypeRecordKind.Enum,
                TypeRecordFlags.Frozen | TypeRecordFlags.SimpleEnum | TypeRecordFlags.OptionSet) with { RawValueTypeName = "UInt" };
            var configurable = MakeRecord("Configurable", "IConfigurable", TypeRecordKind.Protocol, TypeRecordFlags.HasAssociatedTypes);
            var native = MakeRecord("Url", "Url", TypeRecordKind.Struct, TypeRecordFlags.None) with
            {
                NativeTypeName = CSharpTypeName.FromNamespaceAndName("Foundation", "NSUrl"),
            };
            var nested = MakeRecord("Request.InfoKey", "Request_InfoKey", TypeRecordKind.Struct, TypeRecordFlags.Frozen);
            var existential = MakeRecord("AnyHashable", "AnyHashable", TypeRecordKind.Existential, TypeRecordFlags.Frozen);
            var inherited = MakeRecord("Describable", "IDescribable", TypeRecordKind.Protocol, TypeRecordFlags.InheritedRequirementsOnly);
            var handle = MakeRecord("UniqueHandle", "UniqueHandle", TypeRecordKind.Struct,
                TypeRecordFlags.Frozen | TypeRecordFlags.NonCopyable);
            var words = MakeRecord("TwoWords", "TwoWords", TypeRecordKind.Struct,
                TypeRecordFlags.Frozen | TypeRecordFlags.RequiresMemoryManagement) with { InlineSize = 16 };

            var records = new[] { widget, manager, color, options, configurable, native, nested, existential, inherited, handle, words };
            foreach (var record in records)
                module.RegisterType(record.SwiftTypeName, record);

            var dir = CreateTempDir();
            try
            {
                var path = ModuleDatabaseEmitter.Emit(module, dir, NullLogger.Instance);
                Assert.NotNull(path);
                Assert.True(File.Exists(path));
                var xml = XDocument.Load(path);
                AssertRecordAttribute(xml, inherited, "inheritedRequirementsOnly", "true");
                AssertRecordAttribute(xml, configurable, "inheritedRequirementsOnly", null);
                AssertRecordAttribute(xml, handle, "nonCopyable", "true");
                AssertRecordAttribute(xml, widget, "nonCopyable", null);
                AssertRecordAttribute(xml, words, "inlineSize", "16");
                AssertRecordAttribute(xml, widget, "inlineSize", null);
                AssertRecordAttribute(xml, options, "optionSet", "true");
                AssertRecordAttribute(xml, color, "optionSet", null);

                var database = new TypeDatabase();
                await database.LoadModuleDatabaseFromFile(path);
                Assert.True(database.IsModuleProcessed("Shapes"));
                foreach (var expected in records)
                {
                    var key = expected.SwiftTypeName;
                    Assert.True(database.TryGetTypeRecord(key, out var loaded), key.ModuleQualifiedName);
                    Assert.Equal(
                        (key, expected.CSharpTypeName.FullyQualifiedName, expected.MetadataAccessor, expected.Kind,
                            expected.Flags, expected.RawValueTypeName, expected.NativeTypeName?.FullyQualifiedName, expected.InlineSize),
                        (loaded!.SwiftTypeName, loaded.CSharpTypeName.FullyQualifiedName, loaded.MetadataAccessor, loaded.Kind,
                            loaded.Flags, loaded.RawValueTypeName, loaded.NativeTypeName?.FullyQualifiedName, loaded.InlineSize));
                }
            }
            finally { Directory.Delete(dir, true); }
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task Emit_SimpleEnum_PreservesCaseTagCrossing(bool crossesAsCaseTag)
        {
            // A dependent module reconstructs a dependency's enum from this record alone, so whether
            // its values cross as the case tag must survive the module database, or the dependent
            // would hand Swift the tag as a raw value.
            var dir = CreateTempDir();
            try
            {
                var module = new ModuleTypeDatabase("MyLib", "/fake/MyLib.dylib");
                var swiftName = SwiftTypeName.FromModuleQualifiedName("MyLib.Shade");
                var record = new TypeRecord
                {
                    CSharpTypeName = CSharpTypeName.FromNamespaceAndName("MyLib", "Shade"),
                    SwiftTypeName = swiftName,
                    MetadataAccessor = "$s5MyLib5ShadeO",
                    Flags = TypeRecordFlags.Frozen | TypeRecordFlags.SimpleEnum,
                    Kind = TypeRecordKind.Enum,
                    RawValueTypeName = "Int",
                    RawValueCrossesAsCaseTag = crossesAsCaseTag,
                    CaseTagCount = crossesAsCaseTag ? 3 : 0
                };
                module.RegisterType(swiftName, record);

                var path = ModuleDatabaseEmitter.Emit(module, dir, NullLogger.Instance);
                Assert.NotNull(path);
                Assert.Equal(crossesAsCaseTag, File.ReadAllText(path!).Contains("rawValueCrossesAsCaseTag=\"true\""));

                var typeDatabase = new TypeDatabase();
                await typeDatabase.LoadModuleDatabaseFromFile(path!);

                Assert.True(typeDatabase.TryGetTypeRecord(swiftName, out var loaded));
                Assert.Equal(crossesAsCaseTag, loaded!.RawValueCrossesAsCaseTag);
                Assert.Equal(!crossesAsCaseTag, SimpleEnumCrossing.CrossesAsRawValue(loaded));
                // A dependent reading a record without the case list range-checks an incoming tag
                // against the case count, so it travels too.
                Assert.Equal(crossesAsCaseTag ? 3 : 0, loaded.CaseTagCount);
            }
            finally { Directory.Delete(dir, true); }
        }

        [Theory]
        [InlineData(SimpleEnumStorage.CaseTag, "caseTag")]
        [InlineData(SimpleEnumStorage.RawValue, "rawValue")]
        public async Task Emit_SimpleEnum_PreservesHowSwiftStoresIt(SimpleEnumStorage storage, string attribute)
        {
            // A dependent module reads a payload slot holding a dependency's enum at the width this
            // record gives, so how Swift stores the enum must survive the module database.
            var dir = CreateTempDir();
            try
            {
                var module = new ModuleTypeDatabase("MyLib", "/fake/MyLib.dylib");
                var swiftName = SwiftTypeName.FromModuleQualifiedName("MyLib.Shade");
                module.RegisterType(swiftName, new TypeRecord
                {
                    CSharpTypeName = CSharpTypeName.FromNamespaceAndName("MyLib", "Shade"),
                    SwiftTypeName = swiftName,
                    MetadataAccessor = "$s5MyLib5ShadeO",
                    Flags = TypeRecordFlags.Frozen | TypeRecordFlags.SimpleEnum,
                    Kind = TypeRecordKind.Enum,
                    RawValueTypeName = "Int",
                    SimpleEnumStorage = storage,
                });

                var path = ModuleDatabaseEmitter.Emit(module, dir, NullLogger.Instance);
                Assert.NotNull(path);
                Assert.Contains($"storedAs=\"{attribute}\"", File.ReadAllText(path!));

                var typeDatabase = new TypeDatabase();
                await typeDatabase.LoadModuleDatabaseFromFile(path!);

                Assert.True(typeDatabase.TryGetTypeRecord(swiftName, out var loaded));
                Assert.Equal(storage, loaded!.SimpleEnumStorage);
            }
            finally { Directory.Delete(dir, true); }
        }

        [Theory]
        [InlineData(null)]
        [InlineData("bitPattern")]
        public async Task Load_SimpleEnumWithoutAKnownStorage_ReadsUnknown(string? storedAs)
        {
            // A database written before the field, or by a later version with a value this one does
            // not know, leaves the storage unknown, which the payload read treats as it always did.
            var dir = CreateTempDir();
            try
            {
                var attribute = storedAs is null ? string.Empty : $" storedAs=\"{storedAs}\"";
                var path = Path.Combine(dir, "Legacy.xml");
                File.WriteAllText(path, $$"""
                    <?xml version="1.0" encoding="utf-8"?>
                    <swifttypedatabase version="1.0" moduleName="Legacy" modulePath="/fake/Legacy.dylib">
                      <entities>
                        <entity managedNameSpace="Legacy" managedTypeName="Shade">
                          <typedeclaration kind="enum" name="Shade" module="Legacy" frozen="true" simpleEnum="true"{{attribute}} requiresMemoryManagement="false" rawValueType="Int" />
                        </entity>
                      </entities>
                    </swifttypedatabase>
                    """);

                var typeDatabase = new TypeDatabase();
                await typeDatabase.LoadModuleDatabaseFromFile(path);

                Assert.True(typeDatabase.TryGetTypeRecord(SwiftTypeName.FromModuleQualifiedName("Legacy.Shade"), out var loaded));
                Assert.Equal(SimpleEnumStorage.Unknown, loaded!.SimpleEnumStorage);
            }
            finally { Directory.Delete(dir, true); }
        }

        [Fact]
        public async Task Emit_SimpleEnum_PreservesItsCrossingCases()
        {
            // A dependent module maps a dependency's enum constant to its case by name through this
            // list, so names, constants, floors and the slot count (hidden cases included) must survive.
            var dir = CreateTempDir();
            try
            {
                var module = new ModuleTypeDatabase("MyLib", "/fake/MyLib.dylib");
                var swiftName = SwiftTypeName.FromModuleQualifiedName("MyLib.Mode");
                var record = new TypeRecord
                {
                    CSharpTypeName = CSharpTypeName.FromNamespaceAndName("MyLib", "Mode"),
                    SwiftTypeName = swiftName,
                    MetadataAccessor = "$s5MyLib4ModeO",
                    Flags = TypeRecordFlags.SimpleEnum,
                    Kind = TypeRecordKind.Enum,
                    CrossingCases = new[]
                    {
                        new SimpleEnumCrossingCase("on", 1, null),
                        new SimpleEnumCrossingCase("default", 2, "iOS 99.0, *"),
                    },
                    CrossingSlotCount = 3,
                };
                module.RegisterType(swiftName, record);

                var path = ModuleDatabaseEmitter.Emit(module, dir, NullLogger.Instance);
                var typeDatabase = new TypeDatabase();
                await typeDatabase.LoadModuleDatabaseFromFile(path!);

                Assert.True(typeDatabase.TryGetTypeRecord(swiftName, out var loaded));
                Assert.Equal(3, loaded!.CrossingSlotCount);
                Assert.Equal(record.CrossingCases, loaded.CrossingCases);
                var map = SimpleEnumCrossing.GetCaseMap(loaded);
                Assert.NotNull(map);
                Assert.False(map!.IsFrozen);
                Assert.Equal(3, map.SlotCount);
            }
            finally { Directory.Delete(dir, true); }
        }

        [Fact]
        public async Task Emit_SimpleEnum_PreservesThatItsCrossingConstantsAreNameKeyed()
        {
            // A dependent module's wrapper keeps the unnamed values of unknown cases above the
            // dependency's constants; name-keyed constants are 31-bit, so the bound must survive too.
            var dir = CreateTempDir();
            try
            {
                var module = new ModuleTypeDatabase("MyLib", "/fake/MyLib.dylib");
                var swiftName = SwiftTypeName.FromModuleQualifiedName("MyLib.Mode");
                module.RegisterType(swiftName, new TypeRecord
                {
                    CSharpTypeName = CSharpTypeName.FromNamespaceAndName("MyLib", "Mode"),
                    SwiftTypeName = swiftName,
                    MetadataAccessor = "$s5MyLib4ModeO",
                    Flags = TypeRecordFlags.SimpleEnum,
                    Kind = TypeRecordKind.Enum,
                    CrossingCases = new[] { new SimpleEnumCrossingCase("on", 1_200_000_000, null) },
                    CrossingSlotCount = 1,
                    CrossingNameKeyed = true,
                });
                var legacyName = SwiftTypeName.FromModuleQualifiedName("MyLib.Legacy");
                module.RegisterType(legacyName, new TypeRecord
                {
                    CSharpTypeName = CSharpTypeName.FromNamespaceAndName("MyLib", "Legacy"),
                    SwiftTypeName = legacyName,
                    MetadataAccessor = "$s5MyLib6LegacyO",
                    Flags = TypeRecordFlags.SimpleEnum,
                    Kind = TypeRecordKind.Enum,
                    CrossingCases = new[] { new SimpleEnumCrossingCase("on", 0, null) },
                    CrossingSlotCount = 1,
                });

                var path = ModuleDatabaseEmitter.Emit(module, dir, NullLogger.Instance);
                var typeDatabase = new TypeDatabase();
                await typeDatabase.LoadModuleDatabaseFromFile(path!);

                Assert.True(typeDatabase.TryGetTypeRecord(swiftName, out var loaded));
                Assert.True(loaded!.CrossingNameKeyed);
                Assert.Equal(1L << 31, SimpleEnumCrossing.GetCaseMap(loaded)!.ConstantBound);
                Assert.True(typeDatabase.TryGetTypeRecord(legacyName, out var legacy));
                Assert.False(legacy!.CrossingNameKeyed);
                Assert.Equal(1L, SimpleEnumCrossing.GetCaseMap(legacy)!.ConstantBound);
            }
            finally { Directory.Delete(dir, true); }
        }

        [Fact]
        public void Emit_EmptyModule_ReturnsNull()
        {
            var dir = CreateTempDir();
            try
            {
                var module = new ModuleTypeDatabase("EmptyModule", "/fake/Empty.dylib");

                var path = ModuleDatabaseEmitter.Emit(module, dir, NullLogger.Instance);

                Assert.Null(path);
                // Verify no file was written
                Assert.Empty(Directory.GetFiles(dir, "*.xml"));
            }
            finally { Directory.Delete(dir, true); }
        }

        [Fact]
        public void Emit_EntityOrder_IsDeterministic()
        {
            var dir = CreateTempDir();
            try
            {
                // Register types in reverse-alphabetical order to ensure
                // ConcurrentDictionary iteration order doesn't leak through.
                var module = new ModuleTypeDatabase("MyLib", "/fake/MyLib.dylib");
                var names = new[] { "Zebra", "Apple", "Mango" };
                foreach (var name in names)
                {
                    var swiftName = SwiftTypeName.FromModuleQualifiedName($"MyLib.{name}");
                    module.RegisterType(swiftName, new TypeRecord
                    {
                        CSharpTypeName = CSharpTypeName.FromNamespaceAndName("MyLib", name),
                        SwiftTypeName = swiftName,
                        MetadataAccessor = "",
                        Flags = TypeRecordFlags.Frozen,
                        Kind = TypeRecordKind.Struct
                    });
                }

                var path1 = ModuleDatabaseEmitter.Emit(module, dir, NullLogger.Instance);
                var content1 = File.ReadAllText(path1!);

                // Emit again — output must be byte-identical
                File.Delete(path1);
                var path2 = ModuleDatabaseEmitter.Emit(module, dir, NullLogger.Instance);
                var content2 = File.ReadAllText(path2!);

                Assert.Equal(content1, content2);

                // Verify alphabetical order: Apple before Mango before Zebra
                var appleIdx = content1.IndexOf("\"Apple\"", StringComparison.Ordinal);
                var mangoIdx = content1.IndexOf("\"Mango\"", StringComparison.Ordinal);
                var zebraIdx = content1.IndexOf("\"Zebra\"", StringComparison.Ordinal);
                Assert.True(appleIdx < mangoIdx, "Apple should appear before Mango");
                Assert.True(mangoIdx < zebraIdx, "Mango should appear before Zebra");
            }
            finally { Directory.Delete(dir, true); }
        }

        [Fact]
        public async Task Emit_EmittedClassMethods_EmptyList_RoundTripsAsEmptyNotNull()
        {
            // A class whose binding emitted zero instance methods (e.g. all candidates skipped
            // by validation gates) must serialize as an EXPLICIT empty <emittedMethods/> element,
            // not be omitted. Omission round-trips back to null, which the cross-module verifier
            // treats as a legacy database and trusts the Swift IsOverride bit — silently
            // reopening CS0115 for any derived class that overrides into this parent.
            var dir = CreateTempDir();
            try
            {
                var module = new ModuleTypeDatabase("MyLib", "/fake/MyLib.dylib");
                var swiftName = SwiftTypeName.FromModuleQualifiedName("MyLib.SilentParent");
                var record = new TypeRecord
                {
                    CSharpTypeName = CSharpTypeName.FromNamespaceAndName("MyLib", "SilentParent"),
                    SwiftTypeName = swiftName,
                    MetadataAccessor = "$s5MyLib12SilentParentC",
                    Flags = TypeRecordFlags.RequiresMemoryManagement,
                    Kind = TypeRecordKind.Class,
                    EmittedClassMethods = new List<EmittedClassMethod>(),
                };
                module.RegisterType(swiftName, record);

                var path = ModuleDatabaseEmitter.Emit(module, dir, NullLogger.Instance);
                Assert.NotNull(path);

                var xml = File.ReadAllText(path!);
                // The element must be present (closing tag in self-closed or open form)
                Assert.Contains("emittedMethods", xml);

                var typeDatabase = new TypeDatabase();
                await typeDatabase.LoadModuleDatabaseFromFile(path);

                Assert.True(typeDatabase.TryGetTypeRecord(swiftName, out var loaded));
                // Must round-trip as a non-null empty list, NOT null. The verifier
                // distinguishes "processed → zero methods → reject override" from
                // "legacy → unverifiable → trust Swift bit".
                Assert.NotNull(loaded!.EmittedClassMethods);
                Assert.Empty(loaded!.EmittedClassMethods!);
            }
            finally { Directory.Delete(dir, true); }
        }

        [Fact]
        public async Task Emit_EmittedClassMethods_WithCSharpName_RoundTrips()
        {
            // Verify both Swift and C# names persist through XML serialization. The cross-module
            // override verifier compares the persisted CSharpName against the derived class's
            // C# name to catch NameProvider renames (property/nested-type collisions, builder
            // patterns) that Swift name + parameter types alone wouldn't detect.
            var dir = CreateTempDir();
            try
            {
                var module = new ModuleTypeDatabase("MyLib", "/fake/MyLib.dylib");
                var swiftName = SwiftTypeName.FromModuleQualifiedName("MyLib.NamedParent");
                var record = new TypeRecord
                {
                    CSharpTypeName = CSharpTypeName.FromNamespaceAndName("MyLib", "NamedParent"),
                    SwiftTypeName = swiftName,
                    MetadataAccessor = "$s5MyLib11NamedParentC",
                    Flags = TypeRecordFlags.RequiresMemoryManagement,
                    Kind = TypeRecordKind.Class,
                    EmittedClassMethods = new List<EmittedClassMethod>
                    {
                        // Builder rename: Swift `tag()` returning Self collides with a `tag`
                        // property → NameProvider renames to `WithTag`.
                        new("tag", "WithTag", Array.Empty<string>()),
                        new("describe", "Describe", new[] { "Swift.String" }),
                    },
                };
                module.RegisterType(swiftName, record);

                var path = ModuleDatabaseEmitter.Emit(module, dir, NullLogger.Instance);
                Assert.NotNull(path);

                var xml = File.ReadAllText(path!);
                Assert.Contains("csharpName=\"WithTag\"", xml);
                Assert.Contains("csharpName=\"Describe\"", xml);
                Assert.Contains("paramTypes=\"Swift.String\"", xml);

                var typeDatabase = new TypeDatabase();
                await typeDatabase.LoadModuleDatabaseFromFile(path);

                Assert.True(typeDatabase.TryGetTypeRecord(swiftName, out var loaded));
                Assert.NotNull(loaded!.EmittedClassMethods);
                Assert.Equal(2, loaded!.EmittedClassMethods!.Count);

                var tag = loaded!.EmittedClassMethods!.Single(m => m.SwiftName == "tag");
                Assert.Equal("WithTag", tag.CSharpName);
                Assert.Empty(tag.ParameterSwiftTypes);

                var describe = loaded!.EmittedClassMethods!.Single(m => m.SwiftName == "describe");
                Assert.Equal("Describe", describe.CSharpName);
                Assert.Equal(new[] { "Swift.String" }, describe.ParameterSwiftTypes);
            }
            finally { Directory.Delete(dir, true); }
        }

        [Fact]
        public async Task Emit_EmittedClassMethods_VirtualSlot_RoundTrips_AndLegacyReadsAsSlot()
        {
            // A method the parent emitted without a virtual slot (a public, non-open Swift member)
            // persists virtualSlot="false" so a child generated in another pass does not write an
            // `override` against it (CS0506). A method with a slot writes no attribute, so databases
            // written before the attribute existed read every method as having one.
            var dir = CreateTempDir();
            try
            {
                var module = new ModuleTypeDatabase("MyLib", "/fake/MyLib.dylib");
                var swiftName = SwiftTypeName.FromModuleQualifiedName("MyLib.SlotParent");
                var record = new TypeRecord
                {
                    CSharpTypeName = CSharpTypeName.FromNamespaceAndName("MyLib", "SlotParent"),
                    SwiftTypeName = swiftName,
                    MetadataAccessor = "$s5MyLib10SlotParentC",
                    Flags = TypeRecordFlags.RequiresMemoryManagement,
                    Kind = TypeRecordKind.Class,
                    EmittedClassMethods = new List<EmittedClassMethod>
                    {
                        new("open", "Open", Array.Empty<string>()),
                        new("closed", "Closed", Array.Empty<string>(), HasVirtualSlot: false),
                    },
                };
                module.RegisterType(swiftName, record);

                var path = ModuleDatabaseEmitter.Emit(module, dir, NullLogger.Instance);
                var xml = File.ReadAllText(path!);
                Assert.Single(System.Text.RegularExpressions.Regex.Matches(xml, "virtualSlot="));
                Assert.Contains("virtualSlot=\"false\"", xml);

                var typeDatabase = new TypeDatabase();
                await typeDatabase.LoadModuleDatabaseFromFile(path!);
                Assert.True(typeDatabase.TryGetTypeRecord(swiftName, out var loaded));
                Assert.True(loaded!.EmittedClassMethods!.Single(m => m.SwiftName == "open").HasVirtualSlot);
                Assert.False(loaded!.EmittedClassMethods!.Single(m => m.SwiftName == "closed").HasVirtualSlot);
            }
            finally { Directory.Delete(dir, true); }
        }

        [Fact]
        public async Task Emit_EmittedClassMethods_NullList_OmitsElement()
        {
            // Null EmittedClassMethods (non-class records, or class records that haven't run
            // through the populator) must NOT emit an <emittedMethods> element. On read, that
            // absence is what tells the verifier "legacy database, fall back to trusting Swift's
            // IsOverride bit". This preserves compatibility with already-published parent NuGets.
            var dir = CreateTempDir();
            try
            {
                var module = new ModuleTypeDatabase("MyLib", "/fake/MyLib.dylib");
                var swiftName = SwiftTypeName.FromModuleQualifiedName("MyLib.LegacyClass");
                var record = new TypeRecord
                {
                    CSharpTypeName = CSharpTypeName.FromNamespaceAndName("MyLib", "LegacyClass"),
                    SwiftTypeName = swiftName,
                    MetadataAccessor = "$s5MyLib11LegacyClassC",
                    Flags = TypeRecordFlags.RequiresMemoryManagement,
                    Kind = TypeRecordKind.Class,
                    EmittedClassMethods = null,
                };
                module.RegisterType(swiftName, record);

                var path = ModuleDatabaseEmitter.Emit(module, dir, NullLogger.Instance);
                Assert.NotNull(path);

                var xml = File.ReadAllText(path!);
                Assert.DoesNotContain("emittedMethods", xml);

                var typeDatabase = new TypeDatabase();
                await typeDatabase.LoadModuleDatabaseFromFile(path);

                Assert.True(typeDatabase.TryGetTypeRecord(swiftName, out var loaded));
                Assert.Null(loaded!.EmittedClassMethods);
            }
            finally { Directory.Delete(dir, true); }
        }

        [Fact]
        public async Task Emit_SuppressedProxies_RoundTripsThroughXml()
        {
            // RealityFoundation suppresses HasCollisionProxy / HasAnchoringProxy when their
            // EveryProtocol conformance can't satisfy a constraint. RealityKit's umbrella-
            // aware existential marshaler will then emit cross-module qualified references
            // (`RealityFoundation.SwiftInterop.HasCollisionProxy`) that the post-pass must
            // strip. The information flows through the dependency XML, so the round trip
            // here is the contract: emit → load → cross-module set.
            var dir = CreateTempDir();
            try
            {
                var module = new ModuleTypeDatabase("RealityFoundation", "/fake/RealityFoundation.dylib");
                var swiftName = SwiftTypeName.FromModuleQualifiedName("RealityFoundation.Anchor");
                module.RegisterType(swiftName, new TypeRecord
                {
                    CSharpTypeName = CSharpTypeName.FromNamespaceAndName("RealityFoundation", "Anchor"),
                    SwiftTypeName = swiftName,
                    MetadataAccessor = "$s17RealityFoundation6AnchorC",
                    Flags = TypeRecordFlags.RequiresMemoryManagement,
                    Kind = TypeRecordKind.Class,
                });

                var suppressed = new HashSet<string>(StringComparer.Ordinal)
                {
                    "HasCollisionProxy",
                    "HasAnchoringProxy",
                    "ComponentProxy",
                };

                var path = ModuleDatabaseEmitter.Emit(
                    module, dir, NullLogger.Instance, suppressed,
                    suppressedProxyNamespace: "RealityFoundation");
                Assert.NotNull(path);

                var xml = File.ReadAllText(path!);
                Assert.Contains("<suppressedProxies namespace=\"RealityFoundation\">", xml);
                Assert.Contains("name=\"ComponentProxy\"", xml);
                Assert.Contains("name=\"HasAnchoringProxy\"", xml);
                Assert.Contains("name=\"HasCollisionProxy\"", xml);

                // Names must be ordered deterministically so XML diffs stay clean across
                // generator runs (HashSet iteration order is not stable).
                var componentIdx = xml.IndexOf("ComponentProxy", StringComparison.Ordinal);
                var hasAnchoringIdx = xml.IndexOf("HasAnchoringProxy", StringComparison.Ordinal);
                var hasCollisionIdx = xml.IndexOf("HasCollisionProxy", StringComparison.Ordinal);
                Assert.True(componentIdx < hasAnchoringIdx);
                Assert.True(hasAnchoringIdx < hasCollisionIdx);

                var typeDatabase = new TypeDatabase();
                await typeDatabase.LoadModuleDatabaseFromFile(path);

                var crossModule = typeDatabase.GetCrossModuleSuppressedProxyClassNames();
                Assert.Equal(3, crossModule.Count);
                Assert.Contains(("RealityFoundation", "HasCollisionProxy"), crossModule);
                Assert.Contains(("RealityFoundation", "HasAnchoringProxy"), crossModule);
                Assert.Contains(("RealityFoundation", "ComponentProxy"), crossModule);
            }
            finally { Directory.Delete(dir, true); }
        }

        [Fact]
        public async Task Emit_ForwardOnlyProtocols_RoundTripToTheDependentModule()
        {
            // A dependency's forward-only proxies have no reverse carrier, so a dependent module has
            // to mark a member taking one SB0008. Its database carries them by Swift protocol name.
            var dir = CreateTempDir();
            try
            {
                var module = new ModuleTypeDatabase("DepModule", "/fake/DepModule.dylib");
                var swiftName = SwiftTypeName.FromModuleQualifiedName("DepModule.Factory");
                module.RegisterType(swiftName, new TypeRecord
                {
                    CSharpTypeName = CSharpTypeName.FromNamespaceAndName("DepModule", "IFactory"),
                    SwiftTypeName = swiftName,
                    MetadataAccessor = "$s9DepModule7FactoryMp",
                    Flags = TypeRecordFlags.None,
                    Kind = TypeRecordKind.Protocol,
                });

                var path = ModuleDatabaseEmitter.Emit(
                    module, dir, NullLogger.Instance,
                    forwardOnlyProtocolKeys: new[] { "DepModule.Factory", "DepModule.Outer.Tracker" });
                Assert.NotNull(path);
                Assert.Contains("<forwardOnlyProtocols>", File.ReadAllText(path!));

                var typeDatabase = new TypeDatabase();
                await typeDatabase.LoadModuleDatabaseFromFile(path);

                Assert.True(typeDatabase.IsCrossModuleForwardOnlyProtocol("DepModule.Factory"));
                Assert.True(typeDatabase.IsCrossModuleForwardOnlyProtocol("DepModule.Outer.Tracker"));
                Assert.False(typeDatabase.IsCrossModuleForwardOnlyProtocol("DepModule.Tracker"));
            }
            finally { Directory.Delete(dir, true); }
        }

        [Fact]
        public async Task Emit_NoSuppressedProxies_OmitsElement()
        {
            // When a module's emission suppresses zero proxies, the XML must NOT contain
            // an empty <suppressedProxies> element — that would be carrying noise into the
            // dependency contract. Older databases predate this element; the XML schema
            // treats absence as "no cross-module suppressions to thread through".
            var dir = CreateTempDir();
            try
            {
                var module = new ModuleTypeDatabase("CleanModule", "/fake/CleanModule.dylib");
                var swiftName = SwiftTypeName.FromModuleQualifiedName("CleanModule.Widget");
                module.RegisterType(swiftName, new TypeRecord
                {
                    CSharpTypeName = CSharpTypeName.FromNamespaceAndName("CleanModule", "Widget"),
                    SwiftTypeName = swiftName,
                    MetadataAccessor = "$s11CleanModule6WidgetV",
                    Flags = TypeRecordFlags.Frozen,
                    Kind = TypeRecordKind.Struct,
                });

                var path = ModuleDatabaseEmitter.Emit(module, dir, NullLogger.Instance, suppressedProxyClassNames: null);
                Assert.NotNull(path);

                var xml = File.ReadAllText(path!);
                Assert.DoesNotContain("suppressedProxies", xml);

                var typeDatabase = new TypeDatabase();
                await typeDatabase.LoadModuleDatabaseFromFile(path);
                Assert.Empty(typeDatabase.GetCrossModuleSuppressedProxyClassNames());
            }
            finally { Directory.Delete(dir, true); }
        }

        [Fact]
        public async Task Emit_SuppressedProxies_UnionsAcrossLoadedDependencies()
        {
            // The cross-module set returned by TypeDatabase concatenates pairs across all
            // loaded module databases. Two dependencies (RealityFoundation, CoreFoundation-like)
            // each contribute their own suppressed proxies; downstream RealityKit picks
            // up the union and uses it for post-pass body stripping. Provenance is
            // preserved per-pair — a proxy class name shared across two dependencies
            // appears as TWO distinct (module, proxy) entries, not deduplicated, so the
            // post-pass can match the qualified form against the originating module only.
            var dirA = CreateTempDir();
            var dirB = CreateTempDir();
            try
            {
                var moduleA = new ModuleTypeDatabase("ModuleA", "/fake/ModuleA.dylib");
                moduleA.RegisterType(
                    SwiftTypeName.FromModuleQualifiedName("ModuleA.WidgetA"),
                    new TypeRecord
                    {
                        CSharpTypeName = CSharpTypeName.FromNamespaceAndName("ModuleA", "WidgetA"),
                        SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("ModuleA.WidgetA"),
                        MetadataAccessor = "$s7ModuleA7WidgetAV",
                        Kind = TypeRecordKind.Struct,
                        Flags = TypeRecordFlags.Frozen,
                    });

                var moduleB = new ModuleTypeDatabase("ModuleB", "/fake/ModuleB.dylib");
                moduleB.RegisterType(
                    SwiftTypeName.FromModuleQualifiedName("ModuleB.WidgetB"),
                    new TypeRecord
                    {
                        CSharpTypeName = CSharpTypeName.FromNamespaceAndName("ModuleB", "WidgetB"),
                        SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("ModuleB.WidgetB"),
                        MetadataAccessor = "$s7ModuleB7WidgetBV",
                        Kind = TypeRecordKind.Struct,
                        Flags = TypeRecordFlags.Frozen,
                    });

                // ModuleA uses the default-pattern namespace (matches Swift module name).
                // ModuleB uses a CUSTOM C# namespace ("Custom.NestedNs") that diverges from
                // the Swift module name — exercising the schema's `namespace` attribute.
                // The qualified form the post-pass needs to match is keyed on the C#
                // namespace, NOT the Swift module name.
                var pathA = ModuleDatabaseEmitter.Emit(
                    moduleA, dirA, NullLogger.Instance,
                    new HashSet<string>(StringComparer.Ordinal) { "ProxyOne", "ProxyShared" },
                    suppressedProxyNamespace: "ModuleA");
                var pathB = ModuleDatabaseEmitter.Emit(
                    moduleB, dirB, NullLogger.Instance,
                    new HashSet<string>(StringComparer.Ordinal) { "ProxyTwo", "ProxyShared" },
                    suppressedProxyNamespace: "Custom.NestedNs");
                Assert.NotNull(pathA);
                Assert.NotNull(pathB);

                var typeDatabase = new TypeDatabase();
                await typeDatabase.LoadModuleDatabaseFromFile(pathA);
                await typeDatabase.LoadModuleDatabaseFromFile(pathB);

                var crossModule = typeDatabase.GetCrossModuleSuppressedProxyClassNames();
                // ProxyShared appears in both XMLs and is preserved as two distinct
                // (namespace, proxy) pairs — provenance matters because the post-pass only
                // matches the cross-module qualified form `{Namespace}.SwiftInterop.{Proxy}(`,
                // and ModuleA's and ModuleB's namespaces are different (the latter custom).
                Assert.Equal(4, crossModule.Count);
                Assert.Contains(("ModuleA", "ProxyOne"), crossModule);
                Assert.Contains(("Custom.NestedNs", "ProxyTwo"), crossModule);
                Assert.Contains(("ModuleA", "ProxyShared"), crossModule);
                Assert.Contains(("Custom.NestedNs", "ProxyShared"), crossModule);
            }
            finally
            {
                Directory.Delete(dirA, true);
                Directory.Delete(dirB, true);
            }
        }

        [Fact]
        public async Task Emit_SuppressedProxies_NamespaceAttributeOmitted_FallsBackToModuleName()
        {
            // Older databases predate the `namespace` attribute. On read, an absent attribute
            // must fall back to the Swift module name — preserving the default-pattern
            // equivalence under which the schema was originally introduced.
            var dir = CreateTempDir();
            try
            {
                var module = new ModuleTypeDatabase("LegacyDep", "/fake/LegacyDep.dylib");
                module.RegisterType(
                    SwiftTypeName.FromModuleQualifiedName("LegacyDep.Anchor"),
                    new TypeRecord
                    {
                        CSharpTypeName = CSharpTypeName.FromNamespaceAndName("LegacyDep", "Anchor"),
                        SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("LegacyDep.Anchor"),
                        MetadataAccessor = "$s9LegacyDep6AnchorC",
                        Flags = TypeRecordFlags.RequiresMemoryManagement,
                        Kind = TypeRecordKind.Class,
                    });

                // Emit WITHOUT a namespace argument — simulates the legacy schema shape.
                var path = ModuleDatabaseEmitter.Emit(
                    module, dir, NullLogger.Instance,
                    new HashSet<string>(StringComparer.Ordinal) { "LegacyProxy" });
                Assert.NotNull(path);

                var xml = File.ReadAllText(path!);
                // No namespace attribute on the element.
                Assert.DoesNotContain("namespace=", xml);
                Assert.Contains("<suppressedProxies>", xml);

                var typeDatabase = new TypeDatabase();
                await typeDatabase.LoadModuleDatabaseFromFile(path);

                var crossModule = typeDatabase.GetCrossModuleSuppressedProxyClassNames();
                // Fallback: namespace = Swift module name.
                Assert.Single(crossModule);
                Assert.Contains(("LegacyDep", "LegacyProxy"), crossModule);
            }
            finally { Directory.Delete(dir, true); }
        }

        [Fact]
        public async Task Emit_WithdrawnType_IsNotAdvertised()
        {
            // A type record is registered BEFORE emission runs, so a type that emission later
            // refuses to declare (malformed ingestion, containment denial, verify-recover
            // withdrawal) would still be advertised to downstream generators. The downstream
            // module then emits generated code naming a type this binding's assembly does not
            // contain — a compile break in code the consumer cannot edit. Withdrawn records must
            // not reach the serialized database.
            var dir = CreateTempDir();
            try
            {
                var module = new ModuleTypeDatabase("PartialModule", "/fake/PartialModule.dylib");
                var kept = SwiftTypeName.FromModuleQualifiedName("PartialModule.Kept");
                var pulled = SwiftTypeName.FromModuleQualifiedName("PartialModule.Pulled");
                module.RegisterType(kept, new TypeRecord
                {
                    CSharpTypeName = CSharpTypeName.FromNamespaceAndName("PartialModule", "Kept"),
                    SwiftTypeName = kept,
                    MetadataAccessor = "$s13PartialModule4KeptV",
                    Flags = TypeRecordFlags.Frozen,
                    Kind = TypeRecordKind.Struct,
                });
                module.RegisterType(pulled, new TypeRecord
                {
                    CSharpTypeName = CSharpTypeName.FromNamespaceAndName("PartialModule", "Pulled"),
                    SwiftTypeName = pulled,
                    MetadataAccessor = "$s13PartialModule6PulledV",
                    Flags = TypeRecordFlags.Frozen,
                    Kind = TypeRecordKind.Struct,
                });

                var path = ModuleDatabaseEmitter.Emit(
                    module, dir, NullLogger.Instance,
                    withdrawnTypeNames: new[] { "PartialModule.Pulled" });
                Assert.NotNull(path);

                var typeDatabase = new TypeDatabase();
                await typeDatabase.LoadModuleDatabaseFromFile(path);

                Assert.True(typeDatabase.TryGetTypeRecord(kept, out _));
                Assert.False(typeDatabase.TryGetTypeRecord(pulled, out _));
            }
            finally { Directory.Delete(dir, true); }
        }

        [Fact]
        public async Task Emit_ObjCClassTheCompanionDoesNotDeclare_IsWithheld()
        {
            // A mixed binding's bridge record for an Objective-C class the companion drops is marked
            // Unemittable, a mark the serialized database does not carry. Advertised, it would read
            // downstream as an ordinary class and resolve to a C# type that does not exist. A declared
            // sibling bridge record stays.
            var dir = CreateTempDir();
            try
            {
                var module = new ModuleTypeDatabase("MixedModule", "/fake/MixedModule.dylib");
                var declared = SwiftTypeName.FromModuleQualifiedName("MixedModule.Declared");
                var dropped = SwiftTypeName.FromModuleQualifiedName("MixedModule.Dropped");
                foreach (var (name, extra) in new[] { (declared, TypeRecordFlags.None), (dropped, TypeRecordFlags.Unemittable) })
                {
                    module.RegisterType(name, new TypeRecord
                    {
                        CSharpTypeName = CSharpTypeName.FromNamespaceAndName("MixedModule", name.Name),
                        SwiftTypeName = name,
                        MetadataAccessor = string.Empty,
                        Flags = TypeRecordFlags.ObjCBridged | TypeRecordFlags.RequiresMemoryManagement | extra,
                        Kind = TypeRecordKind.Class,
                    });
                }

                var path = ModuleDatabaseEmitter.Emit(module, dir, NullLogger.Instance);
                Assert.NotNull(path);

                var typeDatabase = new TypeDatabase();
                await typeDatabase.LoadModuleDatabaseFromFile(path);

                Assert.True(typeDatabase.TryGetTypeRecord(declared, out _));
                Assert.False(typeDatabase.TryGetTypeRecord(dropped, out _));
            }
            finally { Directory.Delete(dir, true); }
        }

        [Fact]
        public async Task Emit_ResolutionOnlyRecords_SurviveWithdrawalFilter()
        {
            // The filter keys on WITHDRAWAL, never on "did this emission declare a C# type".
            // Several records are resolution-only by design: a type owned by the supplement
            // package is declared there, and a view type is projected through the generated
            // bridge rather than declared. Both are declaration-less here yet remain resolvable
            // identities a downstream module must look up, so they must survive even when a
            // sibling type IS withdrawn in the same emission.
            var dir = CreateTempDir();
            try
            {
                var module = new ModuleTypeDatabase("MixedModule", "/fake/MixedModule.dylib");
                var resolutionOnly = SwiftTypeName.FromModuleQualifiedName("MixedModule.ExternallyDeclared");
                var withdrawnName = SwiftTypeName.FromModuleQualifiedName("MixedModule.Withdrawn");
                module.RegisterType(resolutionOnly, new TypeRecord
                {
                    CSharpTypeName = CSharpTypeName.FromNamespaceAndName("MixedModule", "ExternallyDeclared"),
                    SwiftTypeName = resolutionOnly,
                    MetadataAccessor = "$s11MixedModule18ExternallyDeclaredC",
                    Flags = TypeRecordFlags.RequiresMemoryManagement,
                    Kind = TypeRecordKind.Class,
                });
                module.RegisterType(withdrawnName, new TypeRecord
                {
                    CSharpTypeName = CSharpTypeName.FromNamespaceAndName("MixedModule", "Withdrawn"),
                    SwiftTypeName = withdrawnName,
                    MetadataAccessor = "$s11MixedModule9WithdrawnC",
                    Flags = TypeRecordFlags.RequiresMemoryManagement,
                    Kind = TypeRecordKind.Class,
                });

                var path = ModuleDatabaseEmitter.Emit(
                    module, dir, NullLogger.Instance,
                    withdrawnTypeNames: new[] { "MixedModule.Withdrawn" });
                Assert.NotNull(path);

                var typeDatabase = new TypeDatabase();
                await typeDatabase.LoadModuleDatabaseFromFile(path);

                Assert.True(typeDatabase.TryGetTypeRecord(resolutionOnly, out _));
                Assert.False(typeDatabase.TryGetTypeRecord(withdrawnName, out _));
            }
            finally { Directory.Delete(dir, true); }
        }

        [Fact]
        public async Task Emit_NoWithdrawals_EmitsEveryRecord()
        {
            // The common path: nothing was withdrawn, so the filter must be a strict no-op —
            // null and empty must both behave identically to the pre-filter emission.
            foreach (var withdrawals in new[] { (IReadOnlyCollection<string>)null!, Array.Empty<string>() })
            {
                var dir = CreateTempDir();
                try
                {
                    var module = new ModuleTypeDatabase("HealthyModule", "/fake/HealthyModule.dylib");
                    var a = SwiftTypeName.FromModuleQualifiedName("HealthyModule.Alpha");
                    var b = SwiftTypeName.FromModuleQualifiedName("HealthyModule.Beta");
                    module.RegisterType(a, new TypeRecord
                    {
                        CSharpTypeName = CSharpTypeName.FromNamespaceAndName("HealthyModule", "Alpha"),
                        SwiftTypeName = a,
                        MetadataAccessor = "$s13HealthyModule5AlphaV",
                        Flags = TypeRecordFlags.Frozen,
                        Kind = TypeRecordKind.Struct,
                    });
                    module.RegisterType(b, new TypeRecord
                    {
                        CSharpTypeName = CSharpTypeName.FromNamespaceAndName("HealthyModule", "Beta"),
                        SwiftTypeName = b,
                        MetadataAccessor = "$s13HealthyModule4BetaV",
                        Flags = TypeRecordFlags.Frozen,
                        Kind = TypeRecordKind.Struct,
                    });

                    var path = ModuleDatabaseEmitter.Emit(
                        module, dir, NullLogger.Instance, withdrawnTypeNames: withdrawals);
                    Assert.NotNull(path);

                    var typeDatabase = new TypeDatabase();
                    await typeDatabase.LoadModuleDatabaseFromFile(path);
                    Assert.True(typeDatabase.TryGetTypeRecord(a, out _));
                    Assert.True(typeDatabase.TryGetTypeRecord(b, out _));
                }
                finally { Directory.Delete(dir, true); }
            }
        }

        [Fact]
        public async Task Emit_UnknownWithdrawnName_DoesNotDropUnrelatedRecords()
        {
            // Withdrawal names are matched on the module-qualified Swift name. A name that
            // matches no record (a withdrawal in a different module, or a bare type name) must
            // drop nothing — a loose match would silently amputate the dependency contract.
            var dir = CreateTempDir();
            try
            {
                var module = new ModuleTypeDatabase("StableModule", "/fake/StableModule.dylib");
                var widget = SwiftTypeName.FromModuleQualifiedName("StableModule.Widget");
                module.RegisterType(widget, new TypeRecord
                {
                    CSharpTypeName = CSharpTypeName.FromNamespaceAndName("StableModule", "Widget"),
                    SwiftTypeName = widget,
                    MetadataAccessor = "$s12StableModule6WidgetV",
                    Flags = TypeRecordFlags.Frozen,
                    Kind = TypeRecordKind.Struct,
                });

                var path = ModuleDatabaseEmitter.Emit(
                    module, dir, NullLogger.Instance,
                    withdrawnTypeNames: new[] { "Widget", "OtherModule.Widget" });
                Assert.NotNull(path);

                var typeDatabase = new TypeDatabase();
                await typeDatabase.LoadModuleDatabaseFromFile(path);
                Assert.True(typeDatabase.TryGetTypeRecord(widget, out _));
            }
            finally { Directory.Delete(dir, true); }
        }

        [Fact]
        public void Emit_EveryRecordWithdrawn_EmitsNoDatabase()
        {
            // If emission withdrew everything, there is no surface left to advertise. Emitting an
            // empty database would still assert "this module was processed" to a downstream
            // resolver; returning null matches the existing zero-record contract instead.
            var dir = CreateTempDir();
            try
            {
                var module = new ModuleTypeDatabase("EmptiedModule", "/fake/EmptiedModule.dylib");
                var only = SwiftTypeName.FromModuleQualifiedName("EmptiedModule.Only");
                module.RegisterType(only, new TypeRecord
                {
                    CSharpTypeName = CSharpTypeName.FromNamespaceAndName("EmptiedModule", "Only"),
                    SwiftTypeName = only,
                    MetadataAccessor = "$s13EmptiedModule4OnlyV",
                    Flags = TypeRecordFlags.Frozen,
                    Kind = TypeRecordKind.Struct,
                });

                var path = ModuleDatabaseEmitter.Emit(
                    module, dir, NullLogger.Instance,
                    withdrawnTypeNames: new[] { "EmptiedModule.Only" });

                Assert.Null(path);
                Assert.Empty(Directory.GetFiles(dir));
            }
            finally { Directory.Delete(dir, true); }
        }

        [Fact]
        public async Task Emit_RenamedMembers_RoundTripIsLossless()
        {
            // A member rename is a function of the whole sibling set, which a downstream module
            // cannot see — so the producing module's decision has to survive the XML verbatim
            // rather than be recomputed on load.
            var dir = CreateTempDir();
            try
            {
                var module = new ModuleTypeDatabase("RenameModule", "/fake/RenameModule.dylib");
                var swiftName = SwiftTypeName.FromModuleQualifiedName("RenameModule.Endpoint");
                module.RegisterType(swiftName, new TypeRecord
                {
                    CSharpTypeName = CSharpTypeName.FromNamespaceAndName("RenameModule", "Endpoint"),
                    SwiftTypeName = swiftName,
                    MetadataAccessor = "$s12RenameModule8EndpointV",
                    Flags = TypeRecordFlags.Frozen,
                    Kind = TypeRecordKind.Struct,
                    RenamedMembers = new[]
                    {
                        new RenamedMember(RenamedMemberKind.Property, "URL", false, "Url2",
                            NameCollisionScheme.CaseOnlyMemberCollision.ToString()),
                        new RenamedMember(RenamedMemberKind.Property, "endpoint", true, "EndpointValue",
                            NameCollisionScheme.PropertyValueSuffix.ToString()),
                    },
                });

                var path = ModuleDatabaseEmitter.Emit(module, dir, NullLogger.Instance);
                var typeDatabase = new TypeDatabase();
                await typeDatabase.LoadModuleDatabaseFromFile(path!);

                Assert.True(typeDatabase.TryGetTypeRecord(swiftName, out var loaded));
                var renames = loaded!.RenamedMembers;
                Assert.NotNull(renames);
                Assert.Equal(2, renames!.Count);

                var caseOnly = renames.Single(r => r.SwiftName == "URL");
                Assert.Equal(RenamedMemberKind.Property, caseOnly.Kind);
                Assert.Equal("Url2", caseOnly.CSharpName);
                Assert.False(caseOnly.IsStatic);
                Assert.Equal(NameCollisionScheme.CaseOnlyMemberCollision.ToString(), caseOnly.Scheme);

                // Staticness is part of the identity: Swift allows a static and an instance member
                // to share an identifier, so dropping it would make the entry ambiguous.
                var valueSuffixed = renames.Single(r => r.SwiftName == "endpoint");
                Assert.True(valueSuffixed.IsStatic);
                Assert.Equal("EndpointValue", valueSuffixed.CSharpName);
            }
            finally { Directory.Delete(dir, true); }
        }

        [Fact]
        public async Task Emit_NoRenamedMembers_RoundTripsAsEmptyNotNull()
        {
            // Empty and null carry different claims: empty means "this type was processed and
            // renamed nothing", null means "written by a generator that predates the ledger".
            // Collapsing them would let a downstream module read silence as a fact.
            var dir = CreateTempDir();
            try
            {
                var module = new ModuleTypeDatabase("QuietModule", "/fake/QuietModule.dylib");
                var swiftName = SwiftTypeName.FromModuleQualifiedName("QuietModule.Plain");
                module.RegisterType(swiftName, new TypeRecord
                {
                    CSharpTypeName = CSharpTypeName.FromNamespaceAndName("QuietModule", "Plain"),
                    SwiftTypeName = swiftName,
                    MetadataAccessor = "$s11QuietModule5PlainV",
                    Flags = TypeRecordFlags.Frozen,
                    Kind = TypeRecordKind.Struct,
                    RenamedMembers = Array.Empty<RenamedMember>(),
                });

                var path = ModuleDatabaseEmitter.Emit(module, dir, NullLogger.Instance);
                var typeDatabase = new TypeDatabase();
                await typeDatabase.LoadModuleDatabaseFromFile(path!);

                Assert.True(typeDatabase.TryGetTypeRecord(swiftName, out var loaded));
                Assert.NotNull(loaded!.RenamedMembers);
                Assert.Empty(loaded.RenamedMembers!);
            }
            finally { Directory.Delete(dir, true); }
        }

        [Fact]
        public async Task Load_DatabaseWithoutRenamedMembersElement_YieldsNull()
        {
            // The legacy shape: a database emitted before the ledger existed. It must load as
            // "unknown", not as the positive claim "nothing was renamed".
            var dir = CreateTempDir();
            try
            {
                var module = new ModuleTypeDatabase("LegacyModule", "/fake/LegacyModule.dylib");
                var swiftName = SwiftTypeName.FromModuleQualifiedName("LegacyModule.Old");
                module.RegisterType(swiftName, new TypeRecord
                {
                    CSharpTypeName = CSharpTypeName.FromNamespaceAndName("LegacyModule", "Old"),
                    SwiftTypeName = swiftName,
                    MetadataAccessor = "$s12LegacyModule3OldV",
                    Flags = TypeRecordFlags.Frozen,
                    Kind = TypeRecordKind.Struct,
                });

                var path = ModuleDatabaseEmitter.Emit(module, dir, NullLogger.Instance);
                Assert.DoesNotContain("renamedMembers", await File.ReadAllTextAsync(path!));

                var typeDatabase = new TypeDatabase();
                await typeDatabase.LoadModuleDatabaseFromFile(path!);

                Assert.True(typeDatabase.TryGetTypeRecord(swiftName, out var loaded));
                Assert.Null(loaded!.RenamedMembers);
            }
            finally { Directory.Delete(dir, true); }
        }

        [Fact]
        public async Task Emit_DeclaredLayout_PreservesKnownUnknownAndAbsentEvidence()
        {
            var module = new ModuleTypeDatabase("Shapes", "/fake/Shapes.dylib");
            var known = MakeRecord("Known", "Known", TypeRecordKind.Struct, TypeRecordFlags.Frozen) with
            {
                DeclaredLayout = new DeclaredValueLayout(20, 8),
            };
            var unknown = MakeRecord("Unknown", "Unknown", TypeRecordKind.Struct, TypeRecordFlags.Frozen) with
            {
                DeclaredLayoutIndeterminate = true,
            };
            var absent = MakeRecord("Absent", "Absent", TypeRecordKind.Struct, TypeRecordFlags.Frozen);
            var unplaceable = known with
            {
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Shapes.Unplaceable"),
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("Shapes", "Unplaceable"),
                HasUnknownCustomAlignment = true,
            };
            var records = new[]
            {
                (Record: known, Layout: "20:8", Alignment: (string?)null),
                (Record: unknown, Layout: "unknown", Alignment: (string?)null),
                (Record: absent, Layout: (string?)null, Alignment: (string?)null),
                (Record: unplaceable, Layout: "20:8", Alignment: "true"),
            };
            foreach (var (record, _, _) in records)
                module.RegisterType(record.SwiftTypeName, record);

            var dir = CreateTempDir();
            try
            {
                var path = ModuleDatabaseEmitter.Emit(module, dir, NullLogger.Instance);
                Assert.NotNull(path);
                var xml = XDocument.Load(path);
                var database = new TypeDatabase();
                await database.LoadModuleDatabaseFromFile(path);
                foreach (var (record, layout, alignment) in records)
                {
                    AssertRecordAttribute(xml, record, "declaredLayout", layout);
                    AssertRecordAttribute(xml, record, "unknownCustomAlignment", alignment);
                    var key = record.SwiftTypeName;
                    Assert.True(database.TryGetTypeRecord(key, out var loaded), key.ModuleQualifiedName);
                    Assert.Equal(
                        (key, record.DeclaredLayout, record.DeclaredLayoutIndeterminate, record.HasUnknownCustomAlignment),
                        (loaded!.SwiftTypeName, loaded.DeclaredLayout, loaded.DeclaredLayoutIndeterminate, loaded.HasUnknownCustomAlignment));
                }
            }
            finally { Directory.Delete(dir, true); }
        }

        [Fact]
        public async Task LoadModuleDatabase_MalformedDeclaredLayout_IsTreatedAsIndeterminate()
        {
            // Bad alignment would corrupt the offset of a field in a containing struct.
            string[] invalid = ["-4:8", "16:0", "16:6", "16:-8", "16", "16:8:4", "sixteen:8", "", "2147483647:8", "16:8192"];
            var loaded = await LoadMalformedLayouts("declaredLayout", invalid);
            foreach (var (spelling, record) in loaded)
            {
                Assert.True(record.DeclaredLayout is null && record.DeclaredLayoutIndeterminate,
                    $"declaredLayout='{spelling}' must load with an indeterminate layout");
            }
        }

        [Fact]
        public async Task LoadModuleDatabase_MalformedUnknownCustomAlignment_LoadsAsUnplaceable()
        {
            // An unrecognized alignment marker still forbids inline placement even with a known layout.
            var loaded = await LoadMalformedLayouts("unknownCustomAlignment", ["1", "yes", "ture", ""],
                declaredLayout: "16:8");
            foreach (var (spelling, record) in loaded)
            {
                Assert.True(record.DeclaredLayout == new DeclaredValueLayout(16, 8),
                    $"unknownCustomAlignment='{spelling}' must preserve the known size and alignment");
                Assert.True(record.HasUnknownCustomAlignment, $"unknownCustomAlignment='{spelling}' must keep the field unplaceable");
            }
        }

        [Fact]
        public async Task LoadModuleDatabase_ExplicitFalseUnknownCustomAlignment_LoadsAsPlaceable()
        {
            // The one present value that clears the marker, so the fail-closed reading above cannot
            // be mistaken for "any value at all poisons the record".
            var dir = CreateTempDir();
            try
            {
                var path = EmitWithDeclaredLayout(dir, new DeclaredValueLayout(16, 8), out var swiftName,
                    hasUnknownCustomAlignment: true);
                var xml = await File.ReadAllTextAsync(path);
                await File.WriteAllTextAsync(path,
                    xml.Replace("unknownCustomAlignment=\"true\"", "unknownCustomAlignment=\"false\""));

                var typeDatabase = new TypeDatabase();
                await typeDatabase.LoadModuleDatabaseFromFile(path);

                Assert.True(typeDatabase.TryGetTypeRecord(swiftName, out var loaded));
                Assert.False(loaded!.HasUnknownCustomAlignment);
            }
            finally { Directory.Delete(dir, true); }
        }

        private static TypeRecord MakeRecord(string swiftName, string managedName, TypeRecordKind kind, TypeRecordFlags flags) =>
            new()
            {
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"Shapes.{swiftName}"),
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("Bindings", managedName),
                MetadataAccessor = $"$s6Shapes{swiftName.Length}{swiftName}",
                Kind = kind,
                Flags = flags,
            };

        private static void AssertRecordAttribute(XDocument xml, TypeRecord record, string attribute, string? expected)
        {
            var swiftName = record.SwiftTypeName.ModuleQualifiedName;
            var declaration = Assert.Single(xml.Descendants("typedeclaration"),
                element => $"{(string?)element.Attribute("module")}.{(string?)element.Attribute("name")}" == swiftName);
            Assert.Equal((swiftName, attribute, expected), (swiftName, attribute, (string?)declaration.Attribute(attribute)));
        }

        private static async Task<IReadOnlyList<(string Spelling, TypeRecord Record)>> LoadMalformedLayouts(
            string attribute, IReadOnlyList<string> spellings, string? declaredLayout = null)
        {
            var dir = CreateTempDir();
            try
            {
                var path = Path.Combine(dir, "Shapes.xml");
                var entities = new XElement("entities");
                for (var i = 0; i < spellings.Count; i++)
                {
                    entities.Add(new XElement("entity", new XAttribute("managedNameSpace", "Bindings"),
                        new XAttribute("managedTypeName", $"Shape{i}"),
                        new XElement("typedeclaration", new XAttribute("kind", "struct"), new XAttribute("module", "Shapes"),
                            new XAttribute("name", $"Shape{i}"), new XAttribute("frozen", "true"),
                            new XAttribute("requiresMemoryManagement", "false"), new XAttribute(attribute, spellings[i]),
                            declaredLayout is null ? null : new XAttribute("declaredLayout", declaredLayout))));
                }
                var xml = new XDocument(new XElement("swifttypedatabase", new XAttribute("version", "1.0"),
                    new XAttribute("moduleName", "Shapes"), new XAttribute("modulePath", "/fake/Shapes.dylib"), entities));
                xml.Save(path);

                var database = new TypeDatabase();
                await database.LoadModuleDatabaseFromFile(path);
                var loaded = new List<(string, TypeRecord)>();
                for (var i = 0; i < spellings.Count; i++)
                {
                    Assert.True(database.TryGetTypeRecord(SwiftTypeName.FromModuleQualifiedName($"Shapes.Shape{i}"), out var record),
                        $"{attribute}='{spellings[i]}'");
                    loaded.Add((spellings[i], record!));
                }
                return loaded;
            }
            finally { Directory.Delete(dir, true); }
        }

        private static string EmitWithDeclaredLayout(
            string dir,
            DeclaredValueLayout? declaredLayout,
            out SwiftTypeName swiftName,
            bool declaredLayoutIndeterminate = false,
            bool hasUnknownCustomAlignment = false)
        {
            var module = new ModuleTypeDatabase("TestModule", "/fake/TestModule.dylib");
            swiftName = SwiftTypeName.FromModuleQualifiedName("TestModule.Host");
            module.RegisterType(swiftName, new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", "Host"),
                SwiftTypeName = swiftName,
                MetadataAccessor = "$s10TestModule4HostVMa",
                Flags = TypeRecordFlags.Frozen | TypeRecordFlags.RequiresMemoryManagement,
                Kind = TypeRecordKind.Struct,
                DeclaredLayout = declaredLayout,
                DeclaredLayoutIndeterminate = declaredLayoutIndeterminate,
                HasUnknownCustomAlignment = hasUnknownCustomAlignment,
            });

            var path = ModuleDatabaseEmitter.Emit(module, dir, NullLogger.Instance);
            Assert.NotNull(path);
            return path!;
        }

        private static string CreateTempDir()
        {
            var dir = Path.Combine(Path.GetTempPath(), $"mdb_emit_{Guid.NewGuid():N}");
            Directory.CreateDirectory(dir);
            return dir;
        }
    }
}
