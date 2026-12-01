// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// Tests for ClassHandler and ClassHandlerFactory.
/// </summary>
public class ClassHandlerTests
{
    #region Factory Tests

    [Fact]
    public void Factory_Handles_ClassDecl_ReturnsTrue()
    {
        var factory = new ClassHandlerFactory(NullLoggerFactory.Instance);
        var classDecl = CreateClassDecl("MyClass");

        Assert.True(factory.Handles(classDecl));
    }

    [Fact]
    public void Factory_Handles_StructDecl_ReturnsFalse()
    {
        var factory = new ClassHandlerFactory(NullLoggerFactory.Instance);
        var structDecl = CreateStructDecl("MyStruct");

        Assert.False(factory.Handles(structDecl));
    }

    [Fact]
    public void Factory_Handles_EnumDecl_ReturnsFalse()
    {
        var factory = new ClassHandlerFactory(NullLoggerFactory.Instance);
        var enumDecl = CreateEnumDecl("MyEnum");

        Assert.False(factory.Handles(enumDecl));
    }

    [Fact]
    public void Factory_Handles_ProtocolDecl_ReturnsFalse()
    {
        var factory = new ClassHandlerFactory(NullLoggerFactory.Instance);
        var protocolDecl = CreateProtocolDecl("MyProtocol");

        Assert.False(factory.Handles(protocolDecl));
    }

    [Fact]
    public void Factory_Construct_ReturnsHandler()
    {
        var factory = new ClassHandlerFactory(NullLoggerFactory.Instance);

        var handler = factory.Construct();

        Assert.NotNull(handler);
        Assert.IsType<ClassHandler>(handler);
    }

    #endregion

    // The reporter shape for bug 9: a static and instance property project to the same
    // C# member name. A control with distinct names must keep both.
    [Theory]
    [InlineData("keySize", "KeySize", true)]
    [InlineData("blockSize", "BlockSize", false)]
    public void Bug9_StaticAndInstanceProperties_OnlySkipARealProjectedNameCollision(
        string staticName, string projectedStaticName, bool collides)
    {
        var module = EmitterTestHelpers.CreateEmptyModule();
        var type = CreateClassDecl("Registry");
        type.ParentDecl = module;
        type.ModuleDecl = module;
        module.Types.Add(type);

        PropertyDecl Property(string name, bool isStatic)
        {
            var property = TestDecls.Property(name, new NamedTypeSpec("Swift.Int"), isStatic: isStatic);
            property.ParentDecl = type;
            property.ModuleDecl = module;
            var accessor = Assert.Single(property.Accessors).Method;
            accessor.ParentDecl = type;
            accessor.ModuleDecl = module;
            return property;
        }

        type.Properties.Add(Property(staticName, isStatic: true));
        type.Properties.Add(Property("keySize", isStatic: false));
        var database = FixtureModuleFactory.BuildTypeDatabase(module);
        var conductor = new Conductor(NullLoggerFactory.Instance);
        var handler = new ClassHandler(NullLogger.Instance);
        using var cs = new StringWriter();
        using var swift = new StringWriter();

        ReportCollector.Start(module);
        try
        {
            handler.Emit(new CSharpWriter(cs), new SwiftWriter(swift), handler.Marshal(type, database),
                conductor, TypeHandlerContext.Empty);
            var report = ReportCollector.Complete();
            Assert.NotNull(report);
            var duplicates = report!.SkippedItems.Where(item => item.Reason == SkipReason.DuplicateSignature);
            var output = cs.ToString();
            Assert.Single(System.Text.RegularExpressions.Regex.Matches(output, @"(?m)^\s*public (?:\w+ )*KeySize\b"));
            Assert.Contains($"static nint {projectedStaticName}", output);

            if (collides)
            {
                var skip = Assert.Single(duplicates);
                Assert.Equal("keySize", skip.Name);
            }
            else
            {
                Assert.Empty(duplicates);
                Assert.Single(System.Text.RegularExpressions.Regex.Matches(output, @"(?m)^\s*public (?:\w+ )*BlockSize\b"));
            }
        }
        finally
        {
            ReportCollector.Reset();
        }
    }

    #region Helper Methods

    private static ClassDecl CreateClassDecl(string name, string moduleName = "TestModule")
    {
        return new ClassDecl
        {
            Name = name,
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"{moduleName}.{name}"),
            MangledName = $"$s{moduleName.Length}{moduleName}{name.Length}{name}CN",
            Properties = new List<PropertyDecl>(),
            Methods = new List<MethodDecl>(),
            Types = new List<TypeDecl>(),
            Operators = new List<OperatorDecl>(),
            Subscripts = new List<SubscriptDecl>(),
            GenericParameters = new List<GenericArgumentDecl>(),
            Conformances = new List<TypeConformance>(),
            ParentDecl = null,
            ModuleDecl = null
        };
    }

    private static StructDecl CreateStructDecl(string name, string moduleName = "TestModule")
    {
        return new StructDecl
        {
            Name = name,
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"{moduleName}.{name}"),
            MangledName = $"$s{moduleName.Length}{moduleName}{name.Length}{name}VN",
            Properties = new List<PropertyDecl>(),
            Methods = new List<MethodDecl>(),
            Types = new List<TypeDecl>(),
            Operators = new List<OperatorDecl>(),
            Subscripts = new List<SubscriptDecl>(),
            GenericParameters = new List<GenericArgumentDecl>(),
            Conformances = new List<TypeConformance>(),
            ParentDecl = null,
            ModuleDecl = null,
            IsFrozen = true,
            MetadataAccessor = ""
        };
    }

    private static EnumDecl CreateEnumDecl(string name, string moduleName = "TestModule")
    {
        return new EnumDecl
        {
            Name = name,
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"{moduleName}.{name}"),
            MangledName = $"$s{moduleName.Length}{moduleName}{name.Length}{name}ON",
            Properties = new List<PropertyDecl>(),
            Methods = new List<MethodDecl>(),
            Types = new List<TypeDecl>(),
            Operators = new List<OperatorDecl>(),
            Subscripts = new List<SubscriptDecl>(),
            Cases = new List<EnumCaseDecl>(),
            GenericParameters = new List<GenericArgumentDecl>(),
            Conformances = new List<TypeConformance>(),
            ParentDecl = null,
            ModuleDecl = null,
            IsFrozen = false,
            MetadataAccessor = ""
        };
    }

    private static ProtocolDecl CreateProtocolDecl(string name, string moduleName = "TestModule")
    {
        return new ProtocolDecl
        {
            Name = name,
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"{moduleName}.{name}"),
            MangledName = $"$s{moduleName.Length}{moduleName}{name.Length}{name}P",
            Properties = new List<PropertyDecl>(),
            Methods = new List<MethodDecl>(),
            Types = new List<TypeDecl>(),
            Operators = new List<OperatorDecl>(),
            Subscripts = new List<SubscriptDecl>(),
            AssociatedTypes = new List<AssociatedTypeDecl>(),
            InheritedProtocols = new List<NamedTypeSpec>(),
            ParentDecl = null,
            ModuleDecl = null
        };
    }

    #endregion
}
