// Copyright (c) Microsoft Corporation.
// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System.IO;
using Xunit;

namespace BindingsGeneration.Tests
{
public class TypeDatabaseTests
{
    // Keep these fixtures aligned with TypeDatabase.ValidateXmlSchema:
    // - root node: <swifttypedatabase version="1.0" moduleName modulePath>
    // - child node: <entities> with at least one <entity>
    // - each entity must include a <typedeclaration> element
    private const string ValidXmlDatabase = """
        <swifttypedatabase version="1.0" moduleName="TestModule" modulePath="/tmp/TestModule.dylib">
          <entities>
            <entity managedTypeName="Widget" managedNameSpace="BindingsGeneration.Tests">
              <typedeclaration module="TestModule" name="Widget" mangledName="$s4Test6WidgetV" frozen="true" requiresMemoryManagement="false" />
            </entity>
          </entities>
        </swifttypedatabase>
        """;

    private const string InvalidXmlDatabase = """
        <swifttypedatabase version="1.0" moduleName="Broken" modulePath="/tmp/Broken.dylib">
          <entities />
        </swifttypedatabase>
        """;

    private const string CoreGraphicsOpaqueHandleXmlDatabase = """
        <swifttypedatabase version="1.0" moduleName="CoreGraphics" modulePath="/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics">
          <entities>
            <entity managedNameSpace="System" managedTypeName="IntPtr">
              <typedeclaration module="CoreGraphics" name="CGImage" mangledName="" frozen="true" requiresMemoryManagement="false" />
            </entity>
            <entity managedNameSpace="System" managedTypeName="IntPtr">
              <typedeclaration module="CoreGraphics" name="CGColor" mangledName="" frozen="true" requiresMemoryManagement="false" />
            </entity>
            <entity managedNameSpace="System" managedTypeName="IntPtr">
              <typedeclaration module="CoreGraphics" name="CGContext" mangledName="" frozen="true" requiresMemoryManagement="false" />
            </entity>
          </entities>
        </swifttypedatabase>
        """;

        [Fact]
        public void RegisterModule_PublishesItsLibraryPathAndRejectsDuplicateRegistration()
        {
            var db = new TypeDatabase();
            const string moduleName = "MyModule";
            Assert.False(db.IsModuleProcessed(moduleName));
            Assert.False(db.IsModuleLoaded(moduleName));
            var missing = Assert.Throws<Exception>(() => db.GetLibraryPath(moduleName));
            Assert.Contains($"Module {moduleName} does not exist in the database.", missing.Message);

            var module = new ModuleTypeDatabase(moduleName, "/fake/path");
            db.AddModuleDatabase(module);
            Assert.True(db.IsModuleProcessed(moduleName));
            Assert.True(db.IsModuleLoaded(moduleName));
            Assert.Equal("/fake/path", db.GetLibraryPath(moduleName));

            var duplicate = Assert.Throws<Exception>(() => db.AddModuleDatabase(module));
            Assert.Contains("already exists in the database", duplicate.Message);
        }

        [Fact]
        public void TryGetTypeRecord_ReturnsTrue_WhenTypeExists()
        {
            var typeDatabase = new TypeDatabase();
            var module = new ModuleTypeDatabase("TestModule", "/fake/path");
            var swiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.MyType");
            var myType = new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("BindingsGeneration.Tests", "MyType"),
                SwiftTypeName = swiftTypeName,
                MetadataAccessor = "mangledAccessor",
                Flags = TypeRecordFlags.Frozen,
                Kind = TypeRecordKind.Struct
            };
            module.RegisterType(swiftTypeName, myType);
            typeDatabase.AddModuleDatabase(module);

            var found = typeDatabase.TryGetTypeRecord(swiftTypeName, out var record);

            Assert.True(found);
            Assert.NotNull(record);
            Assert.Equal("MyType", record!.CSharpTypeName.Name);
        }

        [Fact]
        public void TryGetTypeRecord_ReturnsFalse_WhenTypeDoesNotExist()
        {
            var typeDatabase = new TypeDatabase();
            var module = new ModuleTypeDatabase("TestModule", "/fake/path");
            var swiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.MyType");
            typeDatabase.AddModuleDatabase(module);

            var found = typeDatabase.TryGetTypeRecord(swiftTypeName, out var record);

            Assert.False(found);
            Assert.Null(record);
        }

        [Fact]
        public void AddOutOfModuleTypes_TryGetTypeRecord_ReturnsTrue_WhenOutOfModuleTypeExists()
        {
            var typeDatabase = new TypeDatabase();
            var module = new ModuleTypeDatabase("TestModule", "/fake/path");
            var swiftTypeName = SwiftTypeName.FromModuleQualifiedName("AnotherModule.MyOutOfModuleType");
            typeDatabase.AddModuleDatabase(module);

            var outOfModuleRecord = new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("BindingsGeneration.Tests", "MyOutOfModuleType"),
                SwiftTypeName = swiftTypeName,
                MetadataAccessor = "mangledOutOfModule",
                Flags = TypeRecordFlags.None,
                Kind = TypeRecordKind.Struct
            };

            typeDatabase.AddOutOfModuleTypes(new[]
            {
                (swiftTypeName, outOfModuleRecord)
            });

            var found = typeDatabase.TryGetTypeRecord(swiftTypeName, out var record);

            Assert.True(found);
            Assert.NotNull(record);
            Assert.Equal("MyOutOfModuleType", record!.CSharpTypeName.Name);
            Assert.Equal("AnotherModule", record.SwiftTypeName.Module);
        }

        [Fact]
        public void IsTypeProcessed_ReturnsTrue_WhenTypeProcessed()
        {
            // Arrange
            var typeDatabase = new TypeDatabase();
            var module = new ModuleTypeDatabase("TestModule", "/fake/path");
            var swiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.ProcessedType");
            module.RegisterType(swiftTypeName, new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", "ProcessedType"),
                SwiftTypeName = swiftTypeName,
                MetadataAccessor = string.Empty,
                Flags = TypeRecordFlags.None,
                Kind = TypeRecordKind.Struct
            });
            typeDatabase.AddModuleDatabase(module);

            var result = typeDatabase.IsTypeProcessed(swiftTypeName);

            Assert.True(result);
        }

        [Fact]
        public void IsTypeProcessed_ReturnsFalse_WhenTypeNotProcessed()
        {
            var typeDatabase = new TypeDatabase();
            var module = new ModuleTypeDatabase("TestModule", "/fake/path");
            var swiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.UnprocessedType");

            typeDatabase.AddModuleDatabase(module);

            var result = typeDatabase.IsTypeProcessed(swiftTypeName);

            Assert.False(result);
        }

        [Fact]
        public void TryGetTypeRecord_UsesModuleAlias_WhenAliasModuleProvided()
        {
            var typeDatabase = new TypeDatabase();
            var module = new ModuleTypeDatabase("CoreGraphics", "/fake/path");
            var canonicalTypeName = SwiftTypeName.FromModuleQualifiedName("CoreGraphics.CGSize");
            var aliasTypeName = SwiftTypeName.FromModuleQualifiedName("CoreFoundation.CGSize");
            var record = new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("CoreGraphics", "CGSize"),
                SwiftTypeName = canonicalTypeName,
                MetadataAccessor = "mangledAccessor",
                Flags = TypeRecordFlags.Frozen,
                Kind = TypeRecordKind.Struct
            };
            module.RegisterType(canonicalTypeName, record);
            typeDatabase.AddModuleDatabase(module);

            var found = typeDatabase.TryGetTypeRecord(aliasTypeName, out var aliasedRecord);

            Assert.True(found);
            Assert.NotNull(aliasedRecord);
            Assert.Equal("CGSize", aliasedRecord!.CSharpTypeName.Name);
        }

        [Fact]
        public void IsTypeProcessed_UsesModuleAlias_WhenAliasModuleProvided()
        {
            var typeDatabase = new TypeDatabase();
            var module = new ModuleTypeDatabase("CoreGraphics", "/fake/path");
            var canonicalTypeName = SwiftTypeName.FromModuleQualifiedName("CoreGraphics.CGSize");
            var aliasTypeName = SwiftTypeName.FromModuleQualifiedName("CoreFoundation.CGSize");
            module.RegisterType(canonicalTypeName, new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("CoreGraphics", "CGSize"),
                SwiftTypeName = canonicalTypeName,
                MetadataAccessor = "mangledAccessor",
                Flags = TypeRecordFlags.Frozen,
                Kind = TypeRecordKind.Struct
            });
            typeDatabase.AddModuleDatabase(module);

            var result = typeDatabase.IsTypeProcessed(aliasTypeName);

            Assert.True(result);
        }

        [Fact]
        public void AddOutOfModuleTypes_DuplicateType_DoesNotOverrideExistingRecord()
        {
            var typeDatabase = new TypeDatabase();
            var swiftTypeName = SwiftTypeName.FromModuleQualifiedName("AnotherModule.SharedType");
            var firstRecord = new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("BindingsGeneration.Tests", "First"),
                SwiftTypeName = swiftTypeName,
                MetadataAccessor = "first",
                Flags = TypeRecordFlags.None,
                Kind = TypeRecordKind.Struct
            };
            var secondRecord = new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("BindingsGeneration.Tests", "Second"),
                SwiftTypeName = swiftTypeName,
                MetadataAccessor = "second",
                Flags = TypeRecordFlags.None,
                Kind = TypeRecordKind.Struct
            };

            typeDatabase.AddOutOfModuleTypes(new[] { (swiftTypeName, firstRecord) });
            typeDatabase.AddOutOfModuleTypes(new[] { (swiftTypeName, secondRecord) });

            var found = typeDatabase.TryGetTypeRecord(swiftTypeName, out var record);
            Assert.True(found);
            Assert.NotNull(record);
            Assert.Equal("First", record!.CSharpTypeName.Name);
            Assert.Equal("first", record.MetadataAccessor);
        }

        [Fact]
        public async Task LoadModuleDatabaseFromFile_LegacyXmlLoadsModuleAndDefaultsOmittedAttributes()
        {
            var filePath = Path.GetTempFileName();
            try
            {
                await File.WriteAllTextAsync(filePath, ValidXmlDatabase);

                var typeDatabase = new TypeDatabase();
                await typeDatabase.LoadModuleDatabaseFromFile(filePath);

                Assert.True(typeDatabase.IsModuleProcessed("TestModule"));
                var swiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.Widget");
                Assert.True(typeDatabase.TryGetTypeRecord(swiftTypeName, out var record));
                Assert.NotNull(record);
                Assert.Equal("Widget", record!.CSharpTypeName.Name);
                Assert.Equal(TypeRecordKind.Struct, record.Kind);
                Assert.False(record.Flags.HasFlag(TypeRecordFlags.HasAssociatedTypes));
                Assert.False(record.Flags.HasFlag(TypeRecordFlags.SimpleEnum));
                Assert.Null(record.RawValueTypeName);
                Assert.Equal("/tmp/TestModule.dylib", typeDatabase.GetLibraryPath("TestModule"));
            }
            finally
            {
                File.Delete(filePath);
            }
        }

        [Fact]
        public async Task LoadModuleDatabaseFromFile_InvalidXmlSchema_Throws()
        {
            var filePath = Path.GetTempFileName();
            try
            {
                await File.WriteAllTextAsync(filePath, InvalidXmlDatabase);

                var typeDatabase = new TypeDatabase();
                var ex = await Assert.ThrowsAsync<Exception>(() => typeDatabase.LoadModuleDatabaseFromFile(filePath));
                Assert.Contains("Invalid XML schema", ex.Message);
            }
            finally
            {
                File.Delete(filePath);
            }
        }

        [Fact]
        public async Task LoadModuleDatabaseFromFile_CoreGraphicsOpaqueHandleTypes_MapToIntPtr()
        {
            var filePath = Path.GetTempFileName();
            try
            {
                await File.WriteAllTextAsync(filePath, CoreGraphicsOpaqueHandleXmlDatabase);

                var typeDatabase = new TypeDatabase();
                await typeDatabase.LoadModuleDatabaseFromFile(filePath);

                var expectedTypes = new[] { "CGImage", "CGColor", "CGContext" };
                foreach (var typeName in expectedTypes)
                {
                    var swiftTypeName = SwiftTypeName.FromModuleQualifiedName($"CoreGraphics.{typeName}");
                    Assert.True(typeDatabase.TryGetTypeRecord(swiftTypeName, out var record));
                    Assert.NotNull(record);
                    Assert.Equal("System", record!.CSharpTypeName.Namespace);
                    Assert.Equal("IntPtr", record.CSharpTypeName.Name);
                }
            }
            finally
            {
                File.Delete(filePath);
            }
        }

        [Fact]
        public async Task LoadModuleDatabaseFromFile_PreservesRecordKindsAndTheirFlags()
        {
            const string xml = """
                <swifttypedatabase version="1.0" moduleName="Shapes" modulePath="/fake/Shapes.dylib">
                  <entities>
                    <entity managedNameSpace="Shapes" managedTypeName="Image">
                      <typedeclaration kind="class" name="Image" module="Shapes" mangledName="" frozen="false" requiresMemoryManagement="true" objcBridged="true" />
                    </entity>
                    <entity managedNameSpace="Shapes" managedTypeName="Result">
                      <typedeclaration kind="enum" name="Result" module="Shapes" mangledName="" frozen="true" requiresMemoryManagement="true" />
                    </entity>
                    <entity managedNameSpace="Shapes" managedTypeName="IConfigurable">
                      <typedeclaration kind="protocol" name="Configurable" module="Shapes" mangledName="" frozen="false" requiresMemoryManagement="false" hasAssociatedTypes="true" />
                    </entity>
                    <entity managedNameSpace="Shapes" managedTypeName="Erased">
                      <typedeclaration kind="existential" name="Erased" module="Shapes" mangledName="" frozen="true" requiresMemoryManagement="false" />
                    </entity>
                    <entity managedNameSpace="Shapes" managedTypeName="Color">
                      <typedeclaration kind="enum" name="Color" module="Shapes" mangledName="" frozen="true" requiresMemoryManagement="false" simpleEnum="true" rawValueType="Int" />
                    </entity>
                  </entities>
                </swifttypedatabase>
                """;
            var path = Path.GetTempFileName();
            try
            {
                await File.WriteAllTextAsync(path, xml);
                var db = new TypeDatabase();
                await db.LoadModuleDatabaseFromFile(path);

                (string Name, TypeRecordKind Kind, TypeRecordFlags Flags, string RawType)[] expected =
                [
                    ("Image", TypeRecordKind.Class, TypeRecordFlags.ObjCBridged, null),
                    ("Result", TypeRecordKind.Enum, TypeRecordFlags.None, null),
                    ("Configurable", TypeRecordKind.Protocol, TypeRecordFlags.HasAssociatedTypes, null),
                    ("Erased", TypeRecordKind.Existential, TypeRecordFlags.None, null),
                    ("Color", TypeRecordKind.Enum, TypeRecordFlags.SimpleEnum, "Int"),
                ];
                Assert.All(expected, entry =>
                {
                    Assert.True(db.TryGetTypeRecord(SwiftTypeName.FromModuleQualifiedName($"Shapes.{entry.Name}"), out var record));
                    Assert.Equal(entry.Kind, record!.Kind);
                    if (entry.Flags != TypeRecordFlags.None)
                        Assert.True(record.Flags.HasFlag(entry.Flags));
                    Assert.Equal(entry.RawType, record.RawValueTypeName);
                });
            }
            finally
            {
                File.Delete(path);
            }
        }

        [Fact]
        public void TryGetTypeRecord_ResolvesRefSuffixAlias_BothDirections()
        {
            var typeDatabase = new TypeDatabase();
            var module = new ModuleTypeDatabase("CoreGraphics", "/fake/path");
            var refTypeName = SwiftTypeName.FromModuleQualifiedName("CoreGraphics.CGImageRef");
            module.RegisterType(refTypeName, new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("System", "IntPtr"),
                SwiftTypeName = refTypeName,
                MetadataAccessor = string.Empty,
                Flags = TypeRecordFlags.Frozen,
                Kind = TypeRecordKind.Struct
            });
            typeDatabase.AddModuleDatabase(module);

            var noRefName = SwiftTypeName.FromModuleQualifiedName("CoreGraphics.CGImage");
            Assert.True(typeDatabase.TryGetTypeRecord(noRefName, out var noRefRecord));
            Assert.NotNull(noRefRecord);
            Assert.Equal("IntPtr", noRefRecord!.CSharpTypeName.Name);

            Assert.True(typeDatabase.TryGetTypeRecord(refTypeName, out var refRecord));
            Assert.NotNull(refRecord);
            Assert.Equal("IntPtr", refRecord!.CSharpTypeName.Name);
        }

        [Fact]
        public void TryGetTypeRecord_DoesNotResolveRefSuffixAlias_ForNonCoreFoundationModule()
        {
            // F10 Stage 19: the Foo↔FooRef typedef toggle is a CoreFoundation/CoreGraphics
            // C-interop convention. A non-family module's "…Ref"-suffixed name is a distinct
            // real identity, so neither direction may alias to a sibling that was never
            // registered. (CGImageRef↔CGImage stays covered by the sibling test above.)
            var typeDatabase = new TypeDatabase();
            var module = new ModuleTypeDatabase("MyLib", "/fake/path");
            var refTypeName = SwiftTypeName.FromModuleQualifiedName("MyLib.WidgetRef");
            module.RegisterType(refTypeName, new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("System", "IntPtr"),
                SwiftTypeName = refTypeName,
                MetadataAccessor = string.Empty,
                Flags = TypeRecordFlags.Frozen,
                Kind = TypeRecordKind.Struct
            });
            typeDatabase.AddModuleDatabase(module);

            // The registered Ref name still resolves directly (arm 2), but its non-Ref
            // sibling must NOT be synthesized for a non-family module.
            Assert.True(typeDatabase.TryGetTypeRecord(refTypeName, out _));
            Assert.False(typeDatabase.TryGetTypeRecord(
                SwiftTypeName.FromModuleQualifiedName("MyLib.Widget"), out var aliased));
            Assert.Null(aliased);

            // And the registration predicate the parser uses agrees — no bogus sibling.
            Assert.True(typeDatabase.IsTypeRegistered(refTypeName));
            Assert.False(typeDatabase.IsTypeRegistered(
                SwiftTypeName.FromModuleQualifiedName("MyLib.Widget")));
        }

        [Fact]
        public void GetAllTypeRecords_ReturnsRegisteredRecords()
        {
            var module = new ModuleTypeDatabase("TestModule", "/fake/path");
            var swiftName1 = SwiftTypeName.FromModuleQualifiedName("TestModule.Widget");
            var swiftName2 = SwiftTypeName.FromModuleQualifiedName("TestModule.Gadget");
            module.RegisterType(swiftName1, new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("Test", "Widget"),
                SwiftTypeName = swiftName1,
                MetadataAccessor = "",
                Flags = TypeRecordFlags.Frozen,
                Kind = TypeRecordKind.Struct
            });
            module.RegisterType(swiftName2, new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("Test", "Gadget"),
                SwiftTypeName = swiftName2,
                MetadataAccessor = "",
                Flags = TypeRecordFlags.None,
                Kind = TypeRecordKind.Class
            });

            var records = module.GetAllTypeRecords().ToList();

            Assert.Equal(2, records.Count);
            Assert.Contains(records, r => r.Value.CSharpTypeName.Name == "Widget");
            Assert.Contains(records, r => r.Value.CSharpTypeName.Name == "Gadget");
        }

        [Fact]
        public void GetAllTypeRecords_EmptyModule_ReturnsEmpty()
        {
            var module = new ModuleTypeDatabase("Empty", "/fake/path");
            var records = module.GetAllTypeRecords().ToList();
            Assert.Empty(records);
        }

        [Theory]
        [InlineData("HealthKit.HKWorkoutActivityType", TypeRecordKind.Enum, true, "UInt")]
        [InlineData("HealthKit.HKWorkoutSessionLocationType", TypeRecordKind.Enum, true, "Int")]
        [InlineData("HealthKit.HKWorkoutSwimmingLocationType", TypeRecordKind.Enum, true, "Int")]
        public async Task HealthKitDatabase_EnumTypes_ResolvesCorrectly(
            string typeName, TypeRecordKind expectedKind, bool expectedSimpleEnum, string expectedRawValue)
        {
            var typeDatabase = new TypeDatabase();
            var dbPath = Path.Combine(TestDbDirectory, "HealthKitDatabase.xml");
            await typeDatabase.LoadModuleDatabaseFromFile(dbPath);

            var swiftTypeName = SwiftTypeName.FromModuleQualifiedName(typeName);
            Assert.True(typeDatabase.TryGetTypeRecord(swiftTypeName, out var record),
                $"Type {typeName} should be found in HealthKit database");
            Assert.Equal(expectedKind, record!.Kind);
            Assert.Equal(expectedSimpleEnum, record.Flags.HasFlag(TypeRecordFlags.SimpleEnum));
            Assert.Equal(expectedRawValue, record.RawValueTypeName);
        }

        [Theory]
        [InlineData("simd.simd_float4x4", TypeRecordKind.Struct, true, true, 64)]
        [InlineData("simd.simd_float3", TypeRecordKind.Struct, true, true, 16)]
        [InlineData("simd.simd_quatf", TypeRecordKind.Struct, true, true, 16)]
        public async Task SimdDatabase_StructTypes_ResolvesCorrectly(
            string typeName, TypeRecordKind expectedKind, bool expectedFrozen, bool expectedHasFloatFields, int expectedInlineSize)
        {
            var typeDatabase = new TypeDatabase();
            var dbPath = Path.Combine(TestDbDirectory, "SimdDatabase.xml");
            await typeDatabase.LoadModuleDatabaseFromFile(dbPath);

            var swiftTypeName = SwiftTypeName.FromModuleQualifiedName(typeName);
            Assert.True(typeDatabase.TryGetTypeRecord(swiftTypeName, out var record),
                $"Type {typeName} should be found in simd database");
            Assert.Equal(expectedKind, record!.Kind);
            Assert.Equal(expectedFrozen, record.Flags.HasFlag(TypeRecordFlags.Frozen));
            Assert.Equal(expectedHasFloatFields, record.Flags.HasFlag(TypeRecordFlags.HasFloatFields));
            Assert.Equal(expectedInlineSize, record.InlineSize);
        }

        [Fact]
        public async Task SwiftUIDatabase_PreservesEachFrozenValueTypesRegisterLayout()
        {
            var db = new TypeDatabase();
            await db.LoadModuleDatabaseFromFile(Path.Combine(TestDbDirectory, "SwiftUIDatabase.xml"));

            // SwiftUICore declares these types frozen, so their values pass directly. An unknown
            // composite layout must remain unspecified so lowering can select the C wrapper.
            (string Name, int? Size, string Layout)[] expected =
            [
                ("Color", 8, "p8"),
                ("Font", 8, "p8"),
                ("Animation", 8, "p8"),
                ("Image", 8, "p8"),
                ("AnyView", 8, "p8"),
                ("EdgeInsets", 32, "f8,f8,f8,f8"),
                ("Text", null, null),
                ("Binding", null, null),
            ];
            Assert.All(expected, entry =>
            {
                Assert.True(db.TryGetTypeRecord(SwiftTypeName.FromModuleQualifiedName($"SwiftUI.{entry.Name}"), out var record));
                Assert.Equal(TypeRecordKind.Struct, record!.Kind);
                Assert.True(record.Flags.HasFlag(TypeRecordFlags.Frozen));
                Assert.True(record.Flags.HasFlag(TypeRecordFlags.RequiresMemoryManagement));
                Assert.Equal(entry.Layout, string.IsNullOrEmpty(record.AbiFieldLayout) ? null : record.AbiFieldLayout);
                if (entry.Size is int size)
                    Assert.Equal(size, record.InlineSize);
                if (entry.Name == "EdgeInsets")
                    Assert.True(record.Flags.HasFlag(TypeRecordFlags.HasFloatFields));
            });
        }

        [Fact]
        public async Task SimdDatabase_BoundGenericSIMD3Float_ResolvesToSimdFloat3()
        {
            var typeDatabase = new TypeDatabase();
            var dbPath = Path.Combine(TestDbDirectory, "SimdDatabase.xml");
            await typeDatabase.LoadModuleDatabaseFromFile(dbPath);

            // SIMD3<Float> appears in ABI JSON as a bound generic, but maps to the
            // C simd_float3 typedef. Verify the bound-generic alias resolves correctly.
            var typeSpec = new NamedTypeSpec("Swift.SIMD3");
            typeSpec.GenericParameters.Add(new NamedTypeSpec("Swift.Float"));
            var record = typeDatabase.GetTypeRecordOrAnyType(typeSpec);

            Assert.Equal(TypeRecordKind.Struct, record.Kind);
            Assert.True(record.Flags.HasFlag(TypeRecordFlags.Frozen));
            Assert.True(record.Flags.HasFlag(TypeRecordFlags.HasFloatFields));
            Assert.Equal(16, record.InlineSize);
        }

        [Fact]
        public async Task SimdBoundGenericAlias_RoutesThroughAllLookupPaths()
        {
            // Regression test: alias resolver must be wired into TryGetTypeRecord and
            // IsTypeProcessed, not just GetTypeRecordOrAnyType. Return mapping and
            // parameter mapping go through TryGetTypeRecord / IsTypeProcessed.
            var typeDatabase = new TypeDatabase();
            var dbPath = Path.Combine(TestDbDirectory, "SimdDatabase.xml");
            await typeDatabase.LoadModuleDatabaseFromFile(dbPath);

            var typeSpec = new NamedTypeSpec("Swift.SIMD3");
            typeSpec.GenericParameters.Add(new NamedTypeSpec("Swift.Float"));

            Assert.True(typeDatabase.TryGetTypeRecord(typeSpec, out var record),
                "TryGetTypeRecord must resolve Swift.SIMD3<Swift.Float> via the bound-generic alias.");
            Assert.Equal("simd.simd_float3", record!.SwiftTypeName.ModuleQualifiedName);

            Assert.True(typeDatabase.IsTypeProcessed(typeSpec),
                "IsTypeProcessed must recognise Swift.SIMD3<Swift.Float> via the bound-generic alias.");
        }

        [Fact]
        public async Task SimdDatabase_Quatf_ProjectsAsSystemNumericsQuaternion()
        {
            // RealityFoundation surfaces simd_quatf for orientation/rotation properties on
            // ForceEffect, GeometricPin, ConvexCast, SampledAnimation<simd_quatf>, etc.
            // Swift's simd_quatf wraps a simd_float4 with imaginary lanes (xi, yj, zk) at
            // indices 0–2 and the real lane (w) at index 3 — bit-compatible with
            // System.Numerics.Quaternion's (X, Y, Z, W) field order.
            var typeDatabase = new TypeDatabase();
            var dbPath = Path.Combine(TestDbDirectory, "SimdDatabase.xml");
            await typeDatabase.LoadModuleDatabaseFromFile(dbPath);

            var swiftTypeName = SwiftTypeName.FromModuleQualifiedName("simd.simd_quatf");
            Assert.True(typeDatabase.TryGetTypeRecord(swiftTypeName, out var record),
                "simd.simd_quatf should resolve via SimdDatabase.xml.");
            Assert.Equal("System.Numerics.Quaternion", record!.CSharpTypeName.FullyQualifiedName);
            Assert.Equal("System.Numerics", record.CSharpTypeName.Namespace);
            Assert.Equal("Quaternion", record.CSharpTypeName.Name);
        }

        [Fact]
        public async Task SimdDatabase_Float4x4_ProjectsAsSystemNumericsMatrix4x4()
        {
            // RoomPlan (CapturedRoom.Surface.transform, CapturedRoom.Object.transform) and
            // ARKit both expose simd_float4x4. Projecting onto System.Numerics.Matrix4x4 —
            // 16 contiguous floats in both representations — gives consumers a usable
            // managed type without a custom marshalling helper.
            var typeDatabase = new TypeDatabase();
            var dbPath = Path.Combine(TestDbDirectory, "SimdDatabase.xml");
            await typeDatabase.LoadModuleDatabaseFromFile(dbPath);

            var swiftTypeName = SwiftTypeName.FromModuleQualifiedName("simd.simd_float4x4");
            Assert.True(typeDatabase.TryGetTypeRecord(swiftTypeName, out var record),
                "simd.simd_float4x4 should resolve via SimdDatabase.xml.");
            Assert.Equal("System.Numerics.Matrix4x4", record!.CSharpTypeName.FullyQualifiedName);
            Assert.Equal("System.Numerics", record.CSharpTypeName.Namespace);
            Assert.Equal("Matrix4x4", record.CSharpTypeName.Name);
        }

        [Theory]
        // Token<Kind> is pinned to SwiftBindings.Runtime via TypeOwnerRegistry legacy canonicals,
        // so resolution falls through to the XML module database and preserves the hand-tuned
        // "opaque generic struct" flags.
        [InlineData("ManagedSettings.Token", TypeRecordKind.Struct, false, true)]
        // Application/ActivityCategory/WebDomain are owned by SwiftBindings.Apple. TryGetTypeRecord
        // routes them through AppleSupplementResolver, which sets RequiresMemoryManagement
        // unconditionally and mirrors the manifest's frozen flag (all three manifest entries
        // record frozen: false for these phantom marker structs).
        [InlineData("ManagedSettings.Application", TypeRecordKind.Struct, false, true)]
        [InlineData("ManagedSettings.ActivityCategory", TypeRecordKind.Struct, false, true)]
        [InlineData("ManagedSettings.WebDomain", TypeRecordKind.Struct, false, true)]
        public async Task ManagedSettingsDatabase_TokenAndMarkerTypes_ResolvesCorrectly(
            string typeName, TypeRecordKind expectedKind, bool expectedFrozen, bool expectedRequiresMemory)
        {
            var typeDatabase = new TypeDatabase();
            var dbPath = Path.Combine(TestDbDirectory, "ManagedSettingsDatabase.xml");
            await typeDatabase.LoadModuleDatabaseFromFile(dbPath);

            var swiftTypeName = SwiftTypeName.FromModuleQualifiedName(typeName);
            Assert.True(typeDatabase.TryGetTypeRecord(swiftTypeName, out var record),
                $"Type {typeName} should be found in ManagedSettings database");
            Assert.Equal(expectedKind, record!.Kind);
            Assert.Equal(expectedFrozen, record.Flags.HasFlag(TypeRecordFlags.Frozen));
            Assert.Equal(expectedRequiresMemory, record.Flags.HasFlag(TypeRecordFlags.RequiresMemoryManagement));
        }

        [Theory]
        [InlineData("FamilyControls.ApplicationToken", "ManagedSettings.Token<ManagedSettings.Application>")]
        [InlineData("FamilyControls.ActivityCategoryToken", "ManagedSettings.Token<ManagedSettings.ActivityCategory>")]
        [InlineData("FamilyControls.WebDomainToken", "ManagedSettings.Token<ManagedSettings.WebDomain>")]
        public async Task CrossModuleTypeAlias_ResolvesToCanonicalType(string aliasName, string expectedCanonicalName)
        {
            var typeDatabase = new TypeDatabase();
            var dbPath = Path.Combine(TestDbDirectory, "ManagedSettingsDatabase.xml");
            await typeDatabase.LoadModuleDatabaseFromFile(dbPath);

            var aliasTypeName = SwiftTypeName.FromModuleQualifiedName(aliasName);
            Assert.True(typeDatabase.TryGetTypeRecord(aliasTypeName, out var record),
                $"Type alias {aliasName} should resolve via cross-module alias");
            Assert.Equal("Token", record!.CSharpTypeName.Name);

            // Verify alias resolution preserves generic type arguments
            var resolvedName = typeDatabase.TryResolveTypeAlias(aliasTypeName);
            Assert.NotNull(resolvedName);
            Assert.Equal(expectedCanonicalName, resolvedName);
        }

        [Fact]
        public async Task CrossModuleTypeAlias_IsTypeProcessed_ReturnsTrue()
        {
            var typeDatabase = new TypeDatabase();
            var dbPath = Path.Combine(TestDbDirectory, "ManagedSettingsDatabase.xml");
            await typeDatabase.LoadModuleDatabaseFromFile(dbPath);

            var aliasTypeName = SwiftTypeName.FromModuleQualifiedName("FamilyControls.ApplicationToken");
            Assert.True(typeDatabase.IsTypeProcessed(aliasTypeName),
                "Type alias should be recognized as processed via cross-module alias");
        }

        [Fact]
        public void CrossModuleTypeAlias_UnknownAlias_ReturnsFalse()
        {
            var typeDatabase = new TypeDatabase();
            var unknownAlias = SwiftTypeName.FromModuleQualifiedName("FamilyControls.NonExistentToken");
            Assert.False(typeDatabase.TryGetTypeRecord(unknownAlias, out _),
                "Unknown type alias should not resolve");
        }

        [Theory]
        // Two distinct classes from RealityFoundation prove the fallback is driven by
        // apple-frameworks.json's RealityFoundation→RealityKit compileImportModule entry,
        // not by an Entity-specific code path. If a third RF class is added later it
        // resolves through the same mechanism with no generator changes.
        [InlineData("Entity")]
        [InlineData("Scene")]
        public void TryGetTypeRecord_CompileImportModule_FallsBackToSourceModule(string typeName)
        {
            // Apple ships RealityFoundation under RealityKit's @_implementationOnly umbrella.
            // RealityFoundation's own ABI JSON prints canonical names like "RealityKit.Entity"
            // even though the type's declaration lives in RealityFoundation. The cross-module
            // lookup must rewrite the umbrella-qualified name back onto the source module.
            var typeDatabase = new TypeDatabase();
            var sourceModule = new ModuleTypeDatabase("RealityFoundation", "/fake/RealityFoundation.dylib");
            var declaredName = SwiftTypeName.FromModuleQualifiedName($"RealityFoundation.{typeName}");
            sourceModule.RegisterType(declaredName, new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("RealityFoundation", typeName),
                SwiftTypeName = declaredName,
                MetadataAccessor = string.Empty,
                Flags = TypeRecordFlags.RequiresMemoryManagement,
                Kind = TypeRecordKind.Class
            });
            typeDatabase.AddModuleDatabase(sourceModule);

            // Lookup with the umbrella-qualified name (the form that appears in ABI JSON).
            var umbrellaName = SwiftTypeName.FromModuleQualifiedName($"RealityKit.{typeName}");
            Assert.True(typeDatabase.TryGetTypeRecord(umbrellaName, out var record),
                $"RealityKit.{typeName} must resolve to RealityFoundation.{typeName} via compileImportModule fallback.");
            Assert.NotNull(record);
            Assert.Equal(typeName, record!.CSharpTypeName.Name);
            Assert.Equal("RealityFoundation", record.SwiftTypeName.Module);
            Assert.Equal(TypeRecordKind.Class, record.Kind);

            Assert.True(typeDatabase.IsTypeProcessed(umbrellaName),
                $"IsTypeProcessed must mirror TryGetTypeRecord for RealityKit.{typeName}.");
        }

        [Fact]
        public void TryGetTypeRecord_CompileImportModule_UnknownSourceType_ReturnsFalse()
        {
            // Negative case: the umbrella module is registered as a compile-import target,
            // but the requested type is not declared in any source module. The fallback must
            // not invent a record — emission falls back to the existing AnyType / synthetic
            // ObjC-bridged paths (or null), preserving the prior behaviour for unrelated names.
            var typeDatabase = new TypeDatabase();
            var sourceModule = new ModuleTypeDatabase("RealityFoundation", "/fake/RealityFoundation.dylib");
            var declaredName = SwiftTypeName.FromModuleQualifiedName("RealityFoundation.Entity");
            sourceModule.RegisterType(declaredName, new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("RealityFoundation", "Entity"),
                SwiftTypeName = declaredName,
                MetadataAccessor = string.Empty,
                Flags = TypeRecordFlags.RequiresMemoryManagement,
                Kind = TypeRecordKind.Class
            });
            typeDatabase.AddModuleDatabase(sourceModule);

            var unknownUmbrellaName = SwiftTypeName.FromModuleQualifiedName("RealityKit.NonExistentType");
            Assert.False(typeDatabase.TryGetTypeRecord(unknownUmbrellaName, out var record),
                "Unknown umbrella-qualified type names must not be invented by the compileImport fallback.");
            Assert.Null(record);
            Assert.False(typeDatabase.IsTypeProcessed(unknownUmbrellaName));
        }

        [Fact]
        public void TryGetTypeRecord_CompileImportModule_NoSourceLoaded_ReturnsFalse()
        {
            // When the source module is not present in the database at all, the umbrella
            // lookup must report missing rather than return a stale record from another path.
            // This mirrors what happens during cross-module emission when a downstream
            // consumer references a RealityKit umbrella name without RealityFoundation
            // being part of the current build's loaded modules.
            var typeDatabase = new TypeDatabase();
            var realityKitModule = new ModuleTypeDatabase("RealityKit", "/fake/RealityKit.dylib");
            typeDatabase.AddModuleDatabase(realityKitModule);

            var umbrellaName = SwiftTypeName.FromModuleQualifiedName("RealityKit.Entity");
            Assert.False(typeDatabase.TryGetTypeRecord(umbrellaName, out var record));
            Assert.Null(record);
        }

        [Fact]
        public void IsTypeProcessed_CompileImportModule_UmbrellaLoadedButTypeMissing_FallsBackToSourceModule()
        {
            // Real-world build state: BOTH the umbrella module (RealityKit) AND the source
            // module (RealityFoundation) are loaded, but the umbrella module's TypeDatabase
            // doesn't itself contain Entity (it's declared in RealityFoundation and re-exported
            // through RealityKit's @_implementationOnly umbrella). TryGetTypeRecord falls
            // through to the compileImportModule reverse map; IsTypeProcessed must agree —
            // otherwise downstream emitters that gate on "is this type processed?" treat
            // RealityKit.Entity as unknown and re-fall to the AnyType / SwiftOptional<IntPtr>
            // shape that was subsequently fixed.
            var typeDatabase = new TypeDatabase();
            var umbrellaModule = new ModuleTypeDatabase("RealityKit", "/fake/RealityKit.dylib");
            typeDatabase.AddModuleDatabase(umbrellaModule);

            var sourceModule = new ModuleTypeDatabase("RealityFoundation", "/fake/RealityFoundation.dylib");
            var declaredName = SwiftTypeName.FromModuleQualifiedName("RealityFoundation.Entity");
            sourceModule.RegisterType(declaredName, new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("RealityFoundation", "Entity"),
                SwiftTypeName = declaredName,
                MetadataAccessor = string.Empty,
                Flags = TypeRecordFlags.RequiresMemoryManagement,
                Kind = TypeRecordKind.Class
            });
            typeDatabase.AddModuleDatabase(sourceModule);

            var umbrellaName = SwiftTypeName.FromModuleQualifiedName("RealityKit.Entity");
            // TryGetTypeRecord must resolve via compileImport reverse map.
            Assert.True(typeDatabase.TryGetTypeRecord(umbrellaName, out var record));
            Assert.NotNull(record);
            Assert.Equal("RealityFoundation", record!.SwiftTypeName.Module);
            // IsTypeProcessed must agree — that is the parity bug being asserted here.
            Assert.True(typeDatabase.IsTypeProcessed(umbrellaName),
                "IsTypeProcessed must fall through on a direct-module miss when the umbrella " +
                "module is loaded but the type lives in a compileImportModule source.");
        }

        [Fact]
        public async System.Threading.Tasks.Task LoadModuleDatabaseFromFile_DepDb_ParticipatesInUmbrellaFallback()
        {
            // Apple-framework dep threading: when GenerateAppleFrameworkTarget passes a
            // dep's emitted database (e.g. RealityFoundationDatabase.xml) as
            // --module-database to the primary RealityKit run, the file-loaded module
            // must participate in the same umbrella fallback that an in-process
            // AddModuleDatabase'd module participates in. This pins that the
            // file-load path and the in-process path reach the same lookup state —
            // breaking it would silently re-introduce the 29 cross-module CS0234s
            // fixed even though the threading change in Build.Validation.cs
            // remained intact.
            var tempXml = Path.Combine(
                Path.GetTempPath(),
                $"RealityFoundationDatabase_{Guid.NewGuid():N}.xml");
            File.WriteAllText(tempXml, """
                <swifttypedatabase version="1.0" moduleName="RealityFoundation" modulePath="/fake/RealityFoundation.dylib">
                  <entities>
                    <entity managedTypeName="Entity" managedNameSpace="RealityFoundation">
                      <typedeclaration module="RealityFoundation" name="Entity" mangledName="" frozen="false" requiresMemoryManagement="true" kind="class" />
                    </entity>
                  </entities>
                </swifttypedatabase>
                """);
            try
            {
                var typeDatabase = new TypeDatabase();
                await typeDatabase.LoadModuleDatabaseFromFile(tempXml);

                // Lookup with the umbrella-qualified name (the form RealityKit's ABI JSON prints).
                var umbrellaName = SwiftTypeName.FromModuleQualifiedName("RealityKit.Entity");
                Assert.True(typeDatabase.TryGetTypeRecord(umbrellaName, out var record),
                    "File-loaded RealityFoundation DB must resolve umbrella-qualified RealityKit.Entity.");
                Assert.NotNull(record);
                Assert.Equal("RealityFoundation", record!.SwiftTypeName.Module);
                Assert.Equal("Entity", record.CSharpTypeName.Name);
            }
            finally
            {
                File.Delete(tempXml);
            }
        }

        [Theory]
        [InlineData(null, true, true)]
        [InlineData(ApplePlatform.iOS, true, false)]
        [InlineData(ApplePlatform.tvOS, true, false)]
        [InlineData(ApplePlatform.macOS, false, true)]
        [InlineData(ApplePlatform.MacCatalyst, true, true)]
        public void BuiltInDatabases_IncludeLayoutDatabasesAndSelectPlatformSpecificDatabases(
            ApplePlatform? platform, bool mobileDatabases, bool appKit)
        {
            var databases = BindingsGenerator.GetBuiltInDatabases(platform);
            Assert.Equal(mobileDatabases, databases.Contains("HealthKitDatabase.xml"));
            Assert.Equal(mobileDatabases, databases.Contains("UIKitDatabase.xml"));
            Assert.Equal(appKit, databases.Contains("AppKitDatabase.xml"));
            Assert.Contains("SimdDatabase.xml", databases);
            Assert.Contains("MatterDatabase.xml", databases);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void AddModuleDatabase_CrossModuleRecord_RoutesInEitherLoadOrder(bool ownerFirst)
        {
            // Dependency-chain scenario: package A declares ForeignType in module A. Package B
            // declares `extension A.ForeignType { struct Nested {} }` and serializes the mirror
            // record under moduleName="B" with <typedeclaration module="A" name="ForeignType.Nested">.
            // When the downstream consumer loads both XMLs (A first, then B), the cross-module
            // record must be routed into A's in-memory DB so TryGetTypeRecord (which keys by
            // SwiftTypeName.Module) can find it.
            var typeDatabase = new TypeDatabase();
            var moduleA = new ModuleTypeDatabase("A", "/fake/A.dylib");

            var moduleB = new ModuleTypeDatabase("B", "/fake/B.dylib");
            var nestedTypeName = SwiftTypeName.FromModuleQualifiedName("A.ForeignType.Nested");
            var nestedRecord = new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("BindingsGeneration.Tests", "Nested"),
                SwiftTypeName = nestedTypeName,
                MetadataAccessor = "mangledAccessor",
                Flags = TypeRecordFlags.Frozen,
                Kind = TypeRecordKind.Struct,
            };
            moduleB.RegisterType(nestedTypeName, nestedRecord);
            if (ownerFirst)
            {
                typeDatabase.AddModuleDatabase(moduleA);
                typeDatabase.AddModuleDatabase(moduleB);
            }
            else
            {
                typeDatabase.AddModuleDatabase(moduleB);
                Assert.False(typeDatabase.TryGetTypeRecord(nestedTypeName, out _));
                typeDatabase.AddModuleDatabase(moduleA);
            }

            Assert.True(typeDatabase.TryGetTypeRecord(nestedTypeName, out var resolved));
            Assert.Same(nestedRecord, resolved);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void AddModuleDatabase_CrossModuleRecord_PreservesCanonicalRecordInEitherLoadOrder(bool ownerFirst)
        {
            // Regression: a consumer that declares `extension UInt8: SomeProtocol {}` emits a
            // parser-side product record for Swift.UInt8 into its own database (with the consumer's
            // namespace pattern — e.g. CSharpTypeName="Swift.UInt8"). The cross-module re-home
            // must NOT overwrite the canonical SwiftDatabase.xml record (CSharpTypeName="System.Byte")
            // already loaded in the foreign module's database — otherwise emission falls back to
            // raw Swift names (`Swift.UInt8` instead of `byte`) in every downstream usage.
            var typeDatabase = new TypeDatabase();
            var moduleA = new ModuleTypeDatabase("A", "/fake/A.dylib");
            var sharedTypeName = SwiftTypeName.FromModuleQualifiedName("A.SharedType");
            var canonicalRecord = new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("Canonical.Namespace", "SharedType"),
                SwiftTypeName = sharedTypeName,
                MetadataAccessor = "canonicalAccessor",
                Flags = TypeRecordFlags.Frozen,
                Kind = TypeRecordKind.Struct,
            };
            moduleA.RegisterType(sharedTypeName, canonicalRecord);

            var moduleB = new ModuleTypeDatabase("B", "/fake/B.dylib");
            var consumerBogusRecord = new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("A", "SharedType"),
                SwiftTypeName = sharedTypeName,
                MetadataAccessor = "consumerAccessor",
                Flags = TypeRecordFlags.Frozen,
                Kind = TypeRecordKind.Struct,
            };
            moduleB.RegisterType(sharedTypeName, consumerBogusRecord);
            if (ownerFirst)
            {
                typeDatabase.AddModuleDatabase(moduleA);
                typeDatabase.AddModuleDatabase(moduleB);
            }
            else
            {
                typeDatabase.AddModuleDatabase(moduleB);
                typeDatabase.AddModuleDatabase(moduleA);
            }

            Assert.True(typeDatabase.TryGetTypeRecord(sharedTypeName, out var resolved));
            Assert.Same(canonicalRecord, resolved);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void AddModuleDatabase_CrossModuleRecord_MergesConformancesInEitherLoadOrder(bool ownerFirst)
        {
            // Regression: a third-party module `Ext` declares
            // `extension UInt8: NeedsByte` and emits a parser-side product Swift.UInt8 record
            // with ProtocolConformances=[Ext.NeedsByte]. The cross-module re-home must NOT
            // discard that additive conformance — otherwise the CSM associated-type filter,
            // which walks `TypeRecord.ProtocolConformances` to verify
            // `where S.Element : NeedsByte`, will reject specializations Swift accepts.
            var typeDatabase = new TypeDatabase();
            var swiftModule = new ModuleTypeDatabase("Swift", "/fake/Swift.dylib");
            var uint8Name = SwiftTypeName.FromModuleQualifiedName("Swift.UInt8");
            var existingConformance = SwiftTypeName.FromModuleQualifiedName("Swift.Numeric");
            var canonicalRecord = new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("System", "Byte"),
                SwiftTypeName = uint8Name,
                MetadataAccessor = "canonicalAccessor",
                Flags = TypeRecordFlags.Frozen,
                Kind = TypeRecordKind.Struct,
                ProtocolConformances = new[] { existingConformance },
            };
            swiftModule.RegisterType(uint8Name, canonicalRecord);

            var extModule = new ModuleTypeDatabase("Ext", "/fake/Ext.dylib");
            var additiveConformance = SwiftTypeName.FromModuleQualifiedName("Ext.NeedsByte");
            var extProductRecord = new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("Swift", "UInt8"),
                SwiftTypeName = uint8Name,
                MetadataAccessor = "extAccessor",
                Flags = TypeRecordFlags.Frozen,
                Kind = TypeRecordKind.Struct,
                ProtocolConformances = new[] { additiveConformance },
            };
            extModule.RegisterType(uint8Name, extProductRecord);
            if (ownerFirst)
            {
                typeDatabase.AddModuleDatabase(swiftModule);
                typeDatabase.AddModuleDatabase(extModule);
            }
            else
            {
                typeDatabase.AddModuleDatabase(extModule);
                typeDatabase.AddModuleDatabase(swiftModule);
            }

            Assert.True(typeDatabase.TryGetTypeRecord(uint8Name, out var resolved));
            // Identity fields stay canonical — System.Byte, not Swift.UInt8.
            Assert.Equal("byte", resolved.CSharpTypeName.FullyQualifiedName);
            Assert.Equal("canonicalAccessor", resolved.MetadataAccessor);
            // Both conformances visible to the CSM filter.
            Assert.NotNull(resolved.ProtocolConformances);
            Assert.Contains(resolved.ProtocolConformances!, n => n.ModuleQualifiedName == "Swift.Numeric");
            Assert.Contains(resolved.ProtocolConformances!, n => n.ModuleQualifiedName == "Ext.NeedsByte");
        }

        [Fact]
        public void AddModuleDatabase_CrossModuleRecord_MergesAdditive_WhenCanonicalHasNullConformances()
        {
            // Canonical record's ProtocolConformances is null (legacy database / field absent).
            // The CSM filter treats null as "unverifiable / fail closed" for every protocol, so
            // adopting the incoming list (just the additive edge) is a strict improvement:
            // the additive conformance becomes verifiable; previously-unverifiable stdlib edges
            // stay unverifiable (same fail-closed posture as before).
            var typeDatabase = new TypeDatabase();
            var uint8Name = SwiftTypeName.FromModuleQualifiedName("Swift.UInt8");
            var swiftModule = new ModuleTypeDatabase("Swift", "/fake/Swift.dylib");
            swiftModule.RegisterType(uint8Name, new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("System", "Byte"),
                SwiftTypeName = uint8Name,
                MetadataAccessor = "canonicalAccessor",
                Flags = TypeRecordFlags.Frozen,
                Kind = TypeRecordKind.Struct,
                ProtocolConformances = null,
            });
            typeDatabase.AddModuleDatabase(swiftModule);

            var additiveConformance = SwiftTypeName.FromModuleQualifiedName("Ext.NeedsByte");
            var extModule = new ModuleTypeDatabase("Ext", "/fake/Ext.dylib");
            extModule.RegisterType(uint8Name, new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("Swift", "UInt8"),
                SwiftTypeName = uint8Name,
                MetadataAccessor = "extAccessor",
                Flags = TypeRecordFlags.Frozen,
                Kind = TypeRecordKind.Struct,
                ProtocolConformances = new[] { additiveConformance },
            });
            typeDatabase.AddModuleDatabase(extModule);

            Assert.True(typeDatabase.TryGetTypeRecord(uint8Name, out var resolved));
            Assert.Equal("byte", resolved.CSharpTypeName.FullyQualifiedName);
            Assert.NotNull(resolved.ProtocolConformances);
            Assert.Single(resolved.ProtocolConformances!);
            Assert.Equal("Ext.NeedsByte", resolved.ProtocolConformances![0].ModuleQualifiedName);
        }

        /// <summary>
        /// Points to the runtime XML databases directory via relative path from the test output.
        /// </summary>
        private static string TestDbDirectory
        {
            get
            {
                // Walk up from test output to repo root, then into runtime
                var dir = AppContext.BaseDirectory;
                while (dir != null && !Directory.Exists(Path.Combine(dir, ".nuke")))
                    dir = Path.GetDirectoryName(dir);
                if (dir == null)
                    throw new InvalidOperationException(
                        $"Cannot find repo root (.nuke directory) walking up from {AppContext.BaseDirectory}");
                return Path.Combine(dir, "src", "Swift.Runtime", "src", "Swift");
            }
        }
    }
}
