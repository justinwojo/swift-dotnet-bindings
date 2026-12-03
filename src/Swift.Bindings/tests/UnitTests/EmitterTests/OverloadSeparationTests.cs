// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using BindingsGeneration;
using Swift.Runtime;
using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// <see cref="OverloadAmbiguityGuard.AreSeparated(IReadOnlyList{string}, IReadOnlyList{string}, IReadOnlyList{TypeSpec?}?, IReadOnlyList{TypeSpec?}?, ITypeDatabase?)"/>:
/// two same-length parameter lists are separated when some position's resolved types admit no
/// common argument. A projected name alone cannot tell a generated struct from a class or an enum, so
/// the check reads each position's Swift type from the type database.
/// </summary>
public class OverloadSeparationTests
{
    [Theory]
    // A generated struct, a pure Swift class and a simple enum take only themselves.
    [InlineData("TestModule.Frame", "TestModule.Model", true)]
    [InlineData("TestModule.Frame", "TestModule.Size", true)]
    [InlineData("TestModule.Frame", "TestModule.Tone", true)]
    [InlineData("TestModule.Model", "TestModule.Tone", true)]
    [InlineData("TestModule.Frame", "Swift.Int32", true)]
    [InlineData("Swift.Optional<TestModule.Frame>", "TestModule.Model", true)]
    // Unrelated Swift classes separate; a class and its subclass do not.
    [InlineData("TestModule.SubModel", "TestModule.Other", true)]
    [InlineData("TestModule.Model", "TestModule.SubModel", false)]
    [InlineData("TestModule.SubModel", "TestModule.Model", false)]
    // The constant 0 converts to every numeric type and every enum.
    [InlineData("TestModule.Tone", "Swift.Int32", false)]
    [InlineData("TestModule.Tone", "TestModule.Mode", false)]
    // An Objective-C class separates from generated types, never from a primitive or another
    // Objective-C class (its hierarchy is not all in the database).
    [InlineData("TestModule.Panel", "TestModule.Model", true)]
    [InlineData("TestModule.Panel", "TestModule.Frame", true)]
    [InlineData("TestModule.Panel", "Swift.Int32", false)]
    [InlineData("TestModule.Panel", "TestModule.Window", false)]
    // A runtime-supplied value type may declare conversions from platform or primitive types.
    [InlineData("CoreGraphics.CGRect", "TestModule.Frame", true)]
    [InlineData("CoreGraphics.CGRect", "Swift.Double", false)]
    // Collections separate by their elements. Only a generic struct's projection implements a
    // collection interface, so a collection separates from the other generated kinds.
    [InlineData("Swift.Set<TestModule.Tone>", "Swift.Array<Swift.String>", true)]
    [InlineData("Swift.Array<TestModule.Frame>", "Swift.Array<TestModule.Model>", true)]
    [InlineData("Swift.Array<TestModule.Model>", "Swift.Array<TestModule.SubModel>", false)]
    [InlineData("Swift.Array<TestModule.Frame>", "TestModule.Frame", true)]
    [InlineData("Swift.Array<Swift.String>", "TestModule.Model", true)]
    [InlineData("Swift.Set<TestModule.Tone>", "TestModule.Tone", true)]
    [InlineData("Swift.Array<Swift.Int32>", "Swift.Int32", true)]
    [InlineData("Swift.Array<Swift.Character>", "Swift.String", false)]
    [InlineData("Swift.Array<TestModule.Panel>", "TestModule.Panel", false)]
    [InlineData("Swift.Array<Swift.Double>", "CoreGraphics.CGRect", false)]
    // A protocol, a generic parameter and an unknown type never separate.
    [InlineData("TestModule.Shape", "TestModule.Frame", false)]
    [InlineData("τ_0_0", "TestModule.Frame", false)]
    [InlineData("TestModule.Missing", "TestModule.Frame", false)]
    // Foundation.Data projects to byte[], not to its record's type: byte[] is also an argument for
    // the IEnumerable<byte> of a [UInt8], and for an array of them.
    [InlineData("Foundation.Data", "Swift.Array<Swift.UInt8>", false)]
    [InlineData("Swift.Array<Foundation.Data>", "Swift.Array<Swift.Array<Swift.UInt8>>", false)]
    public void NamedTypes_SeparateByResolvedKind(string left, string right, bool expected)
    {
        var db = CreateTypeDatabase();
        var leftSpec = TypeSpecParser.Parse(left)!;
        var rightSpec = TypeSpecParser.Parse(right)!;
        // The projected names say only "a named type" at both positions, which never separates.
        IReadOnlyList<string> a = ["int", Projected(leftSpec)];
        IReadOnlyList<string> b = ["int", Projected(rightSpec)];
        Assert.False(OverloadAmbiguityGuard.AreSeparated(a, b));

        Assert.Equal(expected, OverloadAmbiguityGuard.AreSeparated(a, b, [null, leftSpec], [null, rightSpec], db));
        Assert.Equal(expected, OverloadAmbiguityGuard.AreSeparated(b, a, [null, rightSpec], [null, leftSpec], db));
    }

    [Theory]
    // Model a / Frame b against Frame b / Model a: positionally every position separates, but
    // T(a: model, b: frame) names each argument into the other's matching parameter, and binds both.
    [InlineData(new[] { "a", "b" }, new[] { "b", "a" }, false)]
    // The other member has no parameter of the name, so a named call reaches only one side.
    [InlineData(new[] { "model", "options" }, new[] { "frame", "options" }, true)]
    [InlineData(new[] { "a", "b" }, new[] { "a", "b" }, true)]
    // A verbatim prefix is not part of the name: `@for2` and `for2` name one parameter, so
    // T(for2: model, @for: frame) binds both sides as the plain spellings do.
    [InlineData(new[] { "for2", "@for" }, new[] { "@for", "@for2" }, false)]
    public void NamedArguments_SeparateOnlyWhereTheNamedParameterIsDisjointToo(string[] leftNames, string[] rightNames, bool expected)
    {
        var db = CreateTypeDatabase();
        TypeSpec model = TypeSpecParser.Parse("TestModule.Model")!, frame = TypeSpecParser.Parse("TestModule.Frame")!;
        IReadOnlyList<string> a = ["global::TestModule.Model", "global::TestModule.Frame"];
        IReadOnlyList<string> b = ["global::TestModule.Frame", "global::TestModule.Model"];

        Assert.Equal(expected, OverloadAmbiguityGuard.AreSeparated(a, b, [model, frame], [frame, model], db, leftNames, rightNames));
        Assert.Equal(expected, OverloadAmbiguityGuard.AreSeparated(b, a, [frame, model], [model, frame], db, rightNames, leftNames));
    }

    /// <summary>The C# parameter text the projection writes for each fixture type.</summary>
    private static string Projected(TypeSpec spec)
    {
        if (spec is not NamedTypeSpec named)
            return "object";
        string Arg(int i) => Projected(named.GenericParameters[i]);
        return named.Name switch
        {
            "Swift.Optional" => Arg(0) + "?",
            "Swift.Array" when Arg(0) == "byte" => "global::System.Collections.Generic.IEnumerable<byte>",
            "Swift.Array" => $"global::System.Collections.Generic.IReadOnlyList<{Arg(0)}>",
            "Swift.Set" => $"global::System.Collections.Generic.IReadOnlySet<{Arg(0)}>",
            "Swift.Int32" => "int",
            "Swift.UInt8" => "byte",
            "Swift.Double" => "double",
            "Swift.String" => "string",
            "Foundation.Data" => "byte[]",
            "CoreGraphics.CGRect" => "global::Swift.CGRect",
            "τ_0_0" => "T",
            _ => "global::" + named.Name,
        };
    }

    private static TypeDatabase CreateTypeDatabase()
    {
        var db = new TypeDatabase();
        var swift = new ModuleTypeDatabase("Swift", "/usr/lib/swift/libswiftCore.dylib");
        db.AddModuleDatabase(swift);

        var core = new ModuleTypeDatabase("CoreGraphics", "/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics");
        core.RegisterType(SwiftTypeName.FromModuleQualifiedName("CoreGraphics.CGRect"), new TypeRecord
        {
            CSharpTypeName = CSharpTypeName.FromNamespaceAndName("Swift", "CGRect"),
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("CoreGraphics.CGRect"),
            MetadataAccessor = "",
            Kind = TypeRecordKind.Struct,
            Flags = TypeRecordFlags.Frozen,
        });
        db.AddModuleDatabase(core);

        var foundation = new ModuleTypeDatabase("Foundation", "/System/Library/Frameworks/Foundation.framework/Foundation");
        foundation.RegisterType(SwiftTypeName.FromModuleQualifiedName("Foundation.Data"), new TypeRecord
        {
            CSharpTypeName = CSharpTypeName.FromNamespaceAndName("Swift.Foundation", "Data"),
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Foundation.Data"),
            MetadataAccessor = "",
            Kind = TypeRecordKind.Struct,
            Flags = TypeRecordFlags.Frozen,
        });
        db.AddModuleDatabase(foundation);

        var module = new ModuleTypeDatabase("TestModule", "/tmp/TestModule.dylib");
        void Register(string name, TypeRecordKind kind, TypeRecordFlags flags = TypeRecordFlags.None, string? superclass = null)
            => module.RegisterType(SwiftTypeName.FromModuleQualifiedName($"TestModule.{name}"), new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", name),
                SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"TestModule.{name}"),
                MetadataAccessor = $"$s10TestModule{name.Length}{name}Ma",
                Kind = kind,
                Flags = flags,
                SuperclassTypeName = superclass == null ? null : SwiftTypeName.FromModuleQualifiedName($"TestModule.{superclass}"),
            });
        Register("Frame", TypeRecordKind.Struct, TypeRecordFlags.Frozen);
        Register("Size", TypeRecordKind.Struct);
        Register("Model", TypeRecordKind.Class);
        Register("SubModel", TypeRecordKind.Class, superclass: "Model");
        Register("Other", TypeRecordKind.Class);
        Register("Tone", TypeRecordKind.Enum, TypeRecordFlags.SimpleEnum);
        Register("Mode", TypeRecordKind.Enum, TypeRecordFlags.SimpleEnum);
        Register("Panel", TypeRecordKind.Class, TypeRecordFlags.ObjCRooted);
        Register("Window", TypeRecordKind.Class, TypeRecordFlags.ObjCRooted);
        Register("Shape", TypeRecordKind.Protocol);
        db.AddModuleDatabase(module);
        return db;
    }
}
