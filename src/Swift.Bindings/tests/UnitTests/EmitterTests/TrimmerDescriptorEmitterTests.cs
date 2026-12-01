// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// Tests for <see cref="TrimmerDescriptorEmitter"/> — the per-module
/// <c>ILLink.Descriptors.xml</c> writer that closes the NativeAOT trimming gap
/// for generated open-generic ISwiftObject types. The descriptor is load-bearing
/// alongside the eager cctor; these tests guard the wire-format invariants ILC depends on.
/// </summary>
public class TrimmerDescriptorEmitterTests
{
    [Fact]
    public void Emit_NoOpenGenerics_ReturnsFalseAndWritesNoFile()
    {
        // Module with zero open-generic ISwiftObject types must not write a dead
        // descriptor file — the csproj wiring is Exists()-gated, and an empty
        // descriptor would still embed in the assembly + root a no-op in ILC.
        var dir = CreateTempDir();
        try
        {
            var ctx = new ModuleEmissionContext { ResolvedNamespace = "MyMod" };

            var wrote = TrimmerDescriptorEmitter.Emit(ctx, dir, "MyMod.Swift.iOS", NullLogger.Instance);

            Assert.False(wrote);
            Assert.False(File.Exists(Path.Combine(dir, TrimmerDescriptorEmitter.FileName)));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Emit_OpenGenerics_WritesOrderedLinkerDescriptorWithQualifiedMetadataNames()
    {
        var dir = CreateTempDir();
        try
        {
            var context = new ModuleEmissionContext { ResolvedNamespace = "Bindings" };
            context.RecordOpenGenericISwiftObjectType("Pair", arity: 2);
            context.PushTypeNesting("Outer");
            context.RecordOpenGenericISwiftObjectType("Box", arity: 1);
            context.PopTypeNesting();
            context.RecordOpenGenericISwiftObjectType("BlittableElementBuffer", arity: 1);

            Assert.True(TrimmerDescriptorEmitter.Emit(context, dir, "Bindings.Swift.iOS", NullLogger.Instance));
            var descriptor = System.Xml.Linq.XDocument.Load(Path.Combine(dir, "ILLink.Descriptors.xml"));
            Assert.Equal("linker", descriptor.Root!.Name.LocalName);
            var assembly = Assert.Single(descriptor.Root.Elements("assembly"));
            Assert.Equal("Bindings.Swift.iOS", (string)assembly.Attribute("fullname")!);
            Assert.Equal(new[]
            {
                ("Bindings.BlittableElementBuffer`1", "all"),
                ("Bindings.Outer/Box`1", "all"),
                ("Bindings.Pair`2", "all"),
            }, assembly.Elements("type").Select(type => ((string)type.Attribute("fullname")!, (string)type.Attribute("preserve")!)));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Emit_MissingResolvedNamespace_Throws()
    {
        // The descriptor names types by fullname; without a resolved namespace the writer
        // would silently emit unqualified names that ILC could not match against the
        // generated assembly. Fail loud instead.
        var dir = CreateTempDir();
        try
        {
            var ctx = new ModuleEmissionContext { ResolvedNamespace = null };
            ctx.RecordOpenGenericISwiftObjectType("Box", arity: 1);

            Assert.Throws<InvalidOperationException>(() =>
                TrimmerDescriptorEmitter.Emit(ctx, dir, "Mod.Swift.iOS", NullLogger.Instance));
            Assert.False(File.Exists(Path.Combine(dir, TrimmerDescriptorEmitter.FileName)));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Emit_NullArguments_Throws()
    {
        var ctx = new ModuleEmissionContext { ResolvedNamespace = "Mod" };
        ctx.RecordOpenGenericISwiftObjectType("Box", arity: 1);

        Assert.Throws<ArgumentNullException>(() =>
            TrimmerDescriptorEmitter.Emit(null!, "/tmp", "asm", NullLogger.Instance));
        Assert.Throws<ArgumentNullException>(() =>
            TrimmerDescriptorEmitter.Emit(ctx, "", "asm", NullLogger.Instance));
        Assert.Throws<ArgumentNullException>(() =>
            TrimmerDescriptorEmitter.Emit(ctx, "/tmp", "", NullLogger.Instance));
    }

    private static string CreateTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"tde_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }
}
