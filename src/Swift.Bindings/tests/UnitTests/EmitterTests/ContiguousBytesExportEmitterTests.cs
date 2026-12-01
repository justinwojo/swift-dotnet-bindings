// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using System.Collections.Generic;
using System.IO;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// <c>byte[] ToArray()</c> for a struct that conforms to <c>ContiguousBytes</c>: its Swift
/// <c>withUnsafeBytes</c> takes a generic closure C# cannot call, so the export is the only way
/// to read its bytes. A generic struct declares its P/Invokes in its non-generic helper class; a
/// non-generic one has no helper class and declares them in its own body. Both must get the member.
/// </summary>
[Collection("ReportCollector")]
public class ContiguousBytesExportEmitterTests
{
    private const string ModuleName = "TestModule";

    [Fact]
    public void NonGenericStruct_DeclaresItsImportInItsOwnBody()
    {
        var structDecl = CreateBytesStruct("Block", generic: false);

        var (cs, swift) = Emit(structDecl, "Block", pinvokeHelperContext: null);

        Assert.Contains("public byte[] ToArray()", cs);
        Assert.Contains("[global::System.Runtime.InteropServices.LibraryImport(", cs);
        Assert.Contains("private static partial nint PInvoke_bytes_", cs);
        // The member calls the import it declared, not a helper class that does not exist.
        Assert.DoesNotContain("Block_PInvoke.", cs);
        AssertSwiftPlumbing(swift, "TestModule.Block");
    }

    [Fact]
    public void GenericStruct_DeclaresItsImportInTheHelperClass()
    {
        var structDecl = CreateBytesStruct("Tag", generic: true);
        var helper = new PInvokeHelperContext("Tag", new[] { "TElement" });

        var (cs, swift) = Emit(structDecl, "Tag<TElement>", helper);

        Assert.Contains("public byte[] ToArray()", cs);
        Assert.Contains("SwiftObjectHelper<Tag<TElement>>.GetTypeMetadata()", cs);
        Assert.Contains($"{helper.HelperClassName}.PInvoke_bytes_", cs);
        Assert.DoesNotContain("LibraryImport", cs);
        var declaration = Assert.Single(helper.Declarations);
        Assert.StartsWith("SBW_Bytes_", declaration.EntryPoint);
        Assert.Equal("nint", declaration.ReturnType);
        AssertSwiftPlumbing(swift, "TestModule.Tag");
    }

    [Fact]
    public void ReadsTheCountFirstAndCopiesOnlyIntoABufferThatHoldsIt()
    {
        var (cs, swift) = Emit(CreateBytesStruct("Block", generic: false), "Block", pinvokeHelperContext: null);

        // The first call asks for the count with no buffer; the copy call passes the count as capacity.
        Assert.Contains("(__parentMeta.Handle, __self, IntPtr.Zero, 0)", cs);
        Assert.Contains("(__parentMeta.Handle, __self, (IntPtr)__dest, __count)", cs);
        Assert.Contains("_payload.DangerousAddRef(ref __success);", cs);
        Assert.Contains("_payload.DangerousRelease();", cs);
        // Swift copies only when the buffer is large enough, and always answers the count.
        Assert.Contains("buffer.count <= capacity", swift);
        Assert.Contains("return buffer.count", swift);
        // A view that shrank between the calls was copied and comes back trimmed; a negative count
        // (the conformance does not hold for these generic arguments) throws rather than allocating.
        Assert.Contains("global::System.Array.Resize(ref __bytes, (int)__copied);", cs);
        Assert.Contains("if (__count < 0)", cs);
        Assert.Contains("throw new global::System.InvalidOperationException(", cs);
    }

    [Fact]
    public void ReadsTheBytesThroughTheConformanceWitness()
    {
        var (_, swift) = Emit(CreateBytesStruct("Tag", generic: true), "Tag<TElement>",
            new PInvokeHelperContext("Tag", new[] { "TElement" }));

        // Through the existential, `withUnsafeBytes` is the ContiguousBytes requirement, not an
        // overload the concrete type may add; a conformance a generic argument does not satisfy
        // answers -1 at run time.
        Assert.Contains("as? any Foundation.ContiguousBytes else { return -1 }", swift);
        Assert.Contains("bytes.withUnsafeBytes", swift);
    }

    [Fact]
    public void KeepsTheExportBesideAToArrayOverloadWithArguments()
    {
        var structDecl = CreateBytesStruct("Block", generic: false);
        structDecl.Methods.Add(Attach(TestDecls.Method(
            "toArray",
            parameters: new[] { TestDecls.Param("limit", new NamedTypeSpec("Swift.Int")) },
            module: ModuleName), structDecl));

        var (cs, _) = Emit(structDecl, "Block", pinvokeHelperContext: null);

        Assert.Contains("public byte[] ToArray()", cs);
    }

    [Fact]
    public void YieldsToASwiftMemberThatAlreadyProjectsToToArray()
    {
        var structDecl = CreateBytesStruct("Block", generic: false);
        structDecl.Methods.Add(Attach(TestDecls.Method("toArray", module: ModuleName), structDecl));

        var (cs, swift) = Emit(structDecl, "Block", pinvokeHelperContext: null);

        Assert.DoesNotContain("public byte[] ToArray()", cs);
        Assert.DoesNotContain("SBW_Bytes_", swift);
    }

    [Fact]
    public void NeedsTheConformance()
    {
        var structDecl = CreateBytesStruct("Block", generic: false);
        structDecl.Conformances.Clear();

        var (cs, _) = Emit(structDecl, "Block", pinvokeHelperContext: null);

        Assert.DoesNotContain("ToArray", cs);
    }

    private static void AssertSwiftPlumbing(string swift, string qualifiedName)
    {
        Assert.Contains($"extension {qualifiedName}: _SBW_Bytes_", swift);
        Assert.Contains("bytes.withUnsafeBytes", swift);
        Assert.Contains("@_cdecl(\"SBW_Bytes_", swift);
        Assert.Contains("-> Swift.Int", swift);
    }

    private static (string CSharp, string Swift) Emit(
        StructDecl structDecl, string typeNameWithGenerics, PInvokeHelperContext? pinvokeHelperContext)
    {
        var typeDatabase = new TypeDatabase();
        typeDatabase.LoadModuleDatabaseFromFile(
            Path.Combine(System.AppDomain.CurrentDomain.BaseDirectory, "Swift", "SwiftDatabase.xml")).Wait();
        typeDatabase.AddModuleDatabase(new ModuleTypeDatabase(ModuleName, "/fake/path"));

        var cs = new StringWriter();
        var swift = new StringWriter();
        ContiguousBytesExportEmitter.EmitIfContiguousBytes(
            new CSharpWriter(cs),
            new SwiftWriter(swift),
            structDecl,
            typeNameWithGenerics,
            typeDatabase,
            new ModuleEmissionContext(),
            pinvokeHelperContext,
            new HashSet<string>(),
            NullLogger.Instance);
        return (cs.ToString(), swift.ToString());
    }

    private static StructDecl CreateBytesStruct(string name, bool generic)
    {
        var module = new ModuleDecl
        {
            Name = ModuleName,
            Properties = new List<PropertyDecl>(),
            Methods = new List<MethodDecl>(),
            Types = new List<TypeDecl>(),
            Dependencies = new List<string>(),
            Protocols = new List<ProtocolDecl>(),
            ParentDecl = null,
            ModuleDecl = null,
        };
        var structDecl = new StructDecl
        {
            Name = name,
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"{ModuleName}.{name}"),
            MangledName = $"$s{ModuleName.Length}{ModuleName}{name.Length}{name}VN",
            Properties = new List<PropertyDecl>(),
            Methods = new List<MethodDecl>(),
            Types = new List<TypeDecl>(),
            Operators = new List<OperatorDecl>(),
            Subscripts = new List<SubscriptDecl>(),
            GenericParameters = generic
                ? new List<GenericArgumentDecl>
                {
                    new("τ_0_0", "Element", new List<GenericParameterConformance>(), new List<GenericParameterConformance>()),
                }
                : new List<GenericArgumentDecl>(),
            Conformances = new List<TypeConformance>(),
            ParentDecl = module,
            ModuleDecl = module,
            IsFrozen = false,
            MetadataAccessor = $"$s{ModuleName.Length}{ModuleName}{name.Length}{name}VMa",
        };
        structDecl.Conformances.Add(new TypeConformance(
            structDecl.SwiftTypeName,
            SwiftTypeName.FromModuleQualifiedName("Foundation.ContiguousBytes"),
            "$sContiguousBytesConformanceDescriptor"));

        // withUnsafeBytes<R>(_ body: (UnsafeRawBufferPointer) throws -> R) rethrows -> R
        var accessor = TestDecls.Method(
            "withUnsafeBytes",
            throws: true,
            parameters: new[] { TestDecls.Param("body", new NamedTypeSpec("Swift.UnsafeRawBufferPointer")) },
            returnType: new NamedTypeSpec("R"),
            module: ModuleName);
        structDecl.Methods.Add(Attach(accessor, structDecl));
        return structDecl;
    }

    private static MethodDecl Attach(MethodDecl method, StructDecl owner)
    {
        method.ParentDecl = owner;
        method.ModuleDecl = owner.ModuleDecl;
        return method;
    }
}
