// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// Tests that SuperclassTypeName on TypeRecord serializes/deserializes through the module database XML.
/// </summary>
public class SuperclassModuleDatabaseTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("Geometry.Shape")]
    public async Task EmitAndLoad_ClassSuperclassRoundTrips(string superclass)
    {
        var directory = Directory.CreateTempSubdirectory("module-superclass-").FullName;
        try
        {
            var module = new ModuleTypeDatabase("Geometry", "/fake/Geometry.dylib");
            var swiftName = SwiftTypeName.FromModuleQualifiedName("Geometry.Square");
            module.RegisterType(swiftName, new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("Geometry", "Square"),
                SwiftTypeName = swiftName,
                MetadataAccessor = "$s8Geometry6SquareCMa",
                Flags = TypeRecordFlags.RequiresMemoryManagement,
                Kind = TypeRecordKind.Class,
                SuperclassTypeName = superclass is null ? null : SwiftTypeName.FromModuleQualifiedName(superclass),
            });

            var path = ModuleDatabaseEmitter.Emit(module, directory, NullLogger.Instance);
            Assert.NotNull(path);
            var xml = System.Xml.Linq.XDocument.Load(path);
            var declaration = Assert.Single(xml.Descendants("typedeclaration"));
            Assert.Equal(superclass, (string)declaration.Attribute("superclass"));

            var db = new TypeDatabase();
            await db.LoadModuleDatabaseFromFile(path);
            Assert.True(db.TryGetTypeRecord(swiftName, out var loaded));
            Assert.Equal(superclass, loaded!.SuperclassTypeName?.ModuleQualifiedName);
            Assert.Equal(superclass is null ? null : "Geometry", loaded.SuperclassTypeName?.Module);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
