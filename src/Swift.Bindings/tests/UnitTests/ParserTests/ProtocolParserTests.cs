// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// Tests for ProtocolDecl and protocol-related parsing functionality.
/// </summary>
public class ProtocolParserTests
{
    [Theory]
    [InlineData(false, false, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    public void CanBeExistential_DependsOnSelfAndAssociatedTypeRequirements(
        bool requiresSelf, bool hasAssociatedType, bool expected)
    {
        var protocol = CreateProtocolDecl("TestProtocol");
        protocol.HasSelfRequirement = requiresSelf;
        if (hasAssociatedType)
            protocol.AssociatedTypes.Add(new AssociatedTypeDecl { Name = "Element" });

        Assert.Equal(expected, protocol.CanBeExistential);
    }

    private static ProtocolDecl CreateProtocolDecl(string name)
    {
        return new ProtocolDecl
        {
            Name = name,
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"TestModule.{name}"),
            MangledName = $"$s10TestModule{name.Length}{name}P",
            Properties = new List<PropertyDecl>(),
            Methods = new List<MethodDecl>(),
            Types = new List<TypeDecl>(),
            Operators = new List<OperatorDecl>(),
            ParentDecl = null,
            ModuleDecl = null
        };
    }
}
