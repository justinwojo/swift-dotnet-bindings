// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using Xunit;

namespace BindingsGeneration.Tests.ReportingTests;

public sealed class GeneratedSwiftCallReaderTests
{
    [Fact]
    public void Accessors_ClassifyOnlyFinalSwiftCallingConvention()
    {
        var scan = Scan("""
            using System.Runtime.CompilerServices;
            using System.Runtime.InteropServices;
            namespace Sample;
            public class Holder {
              public int A { get => AGet(); set => ASet(value); }
              public int B { get => BGet(); set => BSet(value); }
              private int AGet() => ASwift(new SwiftSelf());
              private void ASet(int value) => ACdecl(value, new SwiftSelf());
              private int BGet() => BCdecl(new SwiftSelf());
              private void BSet(int value) => BSwift(value, new SwiftSelf());
              [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvSwift) })]
              [LibraryImport("One", EntryPoint="$sA")] private static partial int ASwift(SwiftSelf self);
              [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvCdecl) })]
              [LibraryImport("One", EntryPoint="A_C")] private static partial void ACdecl(int value, SwiftSelf self);
              [LibraryImport("One", EntryPoint="B_C")] private static partial int BCdecl(SwiftSelf self);
              [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvSwift) })]
              [LibraryImport("One", EntryPoint="$sB")] private static partial void BSwift(int value, SwiftSelf self);
            }
            public readonly struct SwiftSelf { }
            """);

        Assert.Collection(scan.Observations.OrderBy(row => row.PublicName),
            row => { Assert.Equal("A", row.PublicName); Assert.Equal("get", row.Accessor); },
            row => { Assert.Equal("B", row.PublicName); Assert.Equal("set", row.Accessor); });
    }

    [Fact]
    public void TypedSelf_SwiftError_CommentsAndReverseDispatch_AreControls()
    {
        var scan = Scan("""
            using System.Runtime.CompilerServices;
            using System.Runtime.InteropServices;
            namespace Sample;
            public class Holder {
              public void Typed() => TypedImport(new SwiftSelf<int>());
              public void ErrorOnly() => ErrorImport(new SwiftError());
              public string Text() => "SwiftSelf and CallConvSwift"; // SwiftSelf self
              [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvSwift) })]
              private static void Reverse(SwiftSelf self) { }
              [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvSwift) })]
              [LibraryImport("One", EntryPoint="$sTyped")] private static partial void TypedImport(SwiftSelf<int> self);
              [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvSwift) })]
              [LibraryImport("One", EntryPoint="$sError")] private static partial void ErrorImport(SwiftError error);
            }
            public readonly struct SwiftSelf { }
            public readonly struct SwiftSelf<T> { }
            public readonly struct SwiftError { }
            """);

        Assert.Empty(scan.Observations);
        Assert.Empty(scan.UnresolvedSpecimens);
    }

    [Fact]
    public void AllocatingMetatype_IsDistinguishedFromInstanceSelf()
    {
        var row = Assert.Single(Scan("""
            using System;
            using System.Runtime.CompilerServices;
            using System.Runtime.InteropServices;
            namespace Sample;
            public class Holder {
              public Holder() => Create(new SwiftSelf());
              [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvSwift) })]
              [LibraryImport("One", EntryPoint="$sCreate")] private static partial void Create(SwiftSelf _metatypeSelf);
            }
            public readonly struct SwiftSelf { }
            """).Observations);

        Assert.Equal("class_metatype", row.SelfRole);
        Assert.Equal("constructor", row.DeclarationKind);
    }

    [Fact]
    public void ClassStaticMember_ReportsTheClassMetatypeRoleOnAMethodRow()
    {
        var row = Assert.Single(Scan("""
            using System;
            using System.Runtime.CompilerServices;
            using System.Runtime.InteropServices;
            namespace Sample;
            public class Holder {
              public static int Shared() => SharedNative(new SwiftSelf());
              [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvSwift) })]
              [LibraryImport("One", EntryPoint="$sShared")] private static partial int SharedNative(SwiftSelf _metatypeSelf);
            }
            public readonly struct SwiftSelf { }
            """).Observations);

        Assert.Equal("class_metatype", row.SelfRole);
        Assert.Equal("method", row.DeclarationKind);
    }

    [Fact]
    public void SharedCall_PreservesOwnersButDeduplicatesNativeIdentity()
    {
        var scan = Scan("""
            using System.Runtime.CompilerServices;
            using System.Runtime.InteropServices;
            namespace Sample;
            public class A { public void Run() => Native.Invoke(new SwiftSelf()); }
            public class B { public void Run() => Native.Invoke(new SwiftSelf()); }
            internal static partial class Native {
              [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvSwift) })]
              [LibraryImport("One", EntryPoint="$sShared")] internal static partial void Invoke(SwiftSelf self);
            }
            public readonly struct SwiftSelf { }
            """);

        Assert.Equal(2, scan.Observations.Count);
        Assert.Equal(2, scan.Observations.Select(row => row.PublicApiKey).Distinct().Count());
        Assert.Single(scan.Observations.Select(row => row.NativeCall.StableKey).Distinct());
    }

    [Fact]
    public void SameSymbolInDifferentLibraries_RemainsDifferentNativeCalls()
    {
        var scan = Scan("""
            using System.Runtime.CompilerServices;
            using System.Runtime.InteropServices;
            namespace Sample;
            public class Holder {
              public void One() => N1.Invoke(new SwiftSelf());
              public void Two() => N2.Invoke(new SwiftSelf());
            }
            internal static partial class N1 {
              [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvSwift) })]
              [LibraryImport("One", EntryPoint="$sSame")] internal static partial void Invoke(SwiftSelf self);
            }
            internal static partial class N2 {
              [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvSwift) })]
              [LibraryImport("Two", EntryPoint="$sSame")] internal static partial void Invoke(SwiftSelf self);
            }
            public readonly struct SwiftSelf { }
            """);

        Assert.Equal(2, scan.Observations.Count);
        Assert.Equal(2, scan.Observations.Select(row => row.NativeCall.StableKey).Distinct().Count());
    }

    [Fact]
    public void InvokedSwiftFunctionPointer_IsASeparateRoute()
    {
        var row = Assert.Single(Scan("""
            namespace Sample;
            public unsafe class Holder {
              public System.Action Callback { get => Get(); }
              private System.Action Get() => () => {
                var fp = (delegate* unmanaged[Swift]<void*, SwiftSelf, void>)0;
                fp((void*)0, new SwiftSelf());
              };
            }
            public readonly struct SwiftSelf { }
            """).Observations);

        Assert.Equal("get", row.Accessor);
        Assert.Equal("swift_function_pointer", row.Route);
        Assert.Equal("closure_context", row.SelfRole);
        Assert.Null(row.OriginalSwiftSymbol);
    }

    [Fact]
    public void UninvokedFunctionPointerMention_DoesNotBorrowAnUnrelatedInvocation()
    {
        var scan = Scan("""
            namespace Sample;
            public unsafe class Holder {
              public void Inspect() {
                delegate* unmanaged[Swift]<void*, SwiftSelf, void> fp = (delegate* unmanaged[Swift]<void*, SwiftSelf, void>)0;
                System.GC.KeepAlive((nint)fp);
              }
            }
            public readonly struct SwiftSelf { }
            """);

        Assert.Empty(scan.Observations);
    }

    /// <summary>
    /// A directory scan of byte-identical files returns the previous scan's result, and any change
    /// to a file's bytes, even one that keeps its length, scans again.
    /// </summary>
    [Fact]
    public void ScanDirectory_RescansOnlyWhenAFileChanged()
    {
        const string swiftGetter = """
            using System.Runtime.CompilerServices;
            using System.Runtime.InteropServices;
            namespace Sample;
            public class Holder {
              public int A { get => AGet(); }
              private int AGet() => AImport(new SwiftSelf());
              [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvSwift) })]
              [LibraryImport("One", EntryPoint="$sA")] private static partial int AImport(SwiftSelf self);
            }
            public readonly struct SwiftSelf { }
            """;
        var directory = Directory.CreateTempSubdirectory("swiftself-reader-dir-");
        try
        {
            var path = Path.Combine(directory.FullName, "Fixture.cs");
            File.WriteAllText(path, swiftGetter);
            var first = GeneratedSwiftCallReader.ScanDirectory(directory.FullName);
            Assert.Single(first.Observations);
            Assert.Same(first, GeneratedSwiftCallReader.ScanDirectory(directory.FullName));

            // Same length, different convention: the getter now calls through cdecl.
            var cdecl = swiftGetter.Replace("CallConvSwift", "CallConvCdecl", StringComparison.Ordinal);
            Assert.Equal(swiftGetter.Length, cdecl.Length);
            File.WriteAllText(path, cdecl);
            var second = GeneratedSwiftCallReader.ScanDirectory(directory.FullName);
            Assert.NotSame(first, second);
            Assert.Empty(second.Observations);
            Assert.NotEqual(first.InventoryHash, second.InventoryHash);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void ManyFiles_JoinInPathOrder_WhateverOrderTheyAreListedIn()
    {
        var directory = Directory.CreateTempSubdirectory("swiftself-reader-many-");
        try
        {
            // Each public member calls a helper declared in the next file, whose import is Swift-convention:
            // the closure only resolves when every file's callables reach one index. Every file also
            // declares Twin.Same, one row by identity, so the row kept is the one the first file in path
            // order supplies.
            const int count = 24;
            var paths = new List<string>();
            for (var i = 0; i < count; i++)
            {
                var next = (i + 1) % count;
                var path = Path.Combine(directory.FullName, $"File{i:D2}.cs");
                File.WriteAllText(path, $$"""
                    using System.Runtime.CompilerServices;
                    using System.Runtime.InteropServices;
                    namespace Sample;
                    public partial class Holder{{i}} {
                      public int Member{{i}} { get => Shared.Helper{{next}}(); }
                    }
                    public partial class Twin {
                      public int Same { get => Shared.Helper0(); }
                    }
                    public partial class Shared {
                      internal static int Helper{{i}}() => Import{{i}}(new SwiftSelf());
                      [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvSwift) })]
                      [LibraryImport("One", EntryPoint="$sImport{{i}}")] private static partial int Import{{i}}(SwiftSelf self);
                    }
                    {{(i % 5 == 0 ? $"public class Broken{i} {{ int x = ; }}" : "")}}
                    """);
                paths.Add(path);
            }
            File.AppendAllText(paths[0], "public readonly struct SwiftSelf { }\n");

            var forward = GeneratedSwiftCallReader.Scan(paths, directory.FullName);
            var shuffled = GeneratedSwiftCallReader.Scan(paths.AsEnumerable().Reverse().ToList(), directory.FullName);

            Assert.Equal(count + 1, forward.Observations.Count);
            var twin = Assert.Single(forward.Observations, o => o.PublicName == "Same");
            Assert.Equal("File00.cs", Path.GetFileName(twin.GeneratedFile));
            var members = forward.Observations.Where(o => o.PublicName != "Same").ToList();
            Assert.Equal(Enumerable.Range(0, count).Select(i => $"Member{i}").Order(StringComparer.Ordinal),
                members.Select(o => o.PublicName).Order(StringComparer.Ordinal));
            Assert.All(members, o =>
                Assert.Equal($"$sImport{(int.Parse(o.PublicName["Member".Length..]) + 1) % count}", o.NativeCall.EntryPoint));
            Assert.Equal(5, forward.UnresolvedSpecimens.Select(s => s.Split(':')[0]).Distinct().Count());
            Assert.Equal(forward.Observations.Select(Describe), shuffled.Observations.Select(Describe));
            Assert.Equal(forward.UnresolvedSpecimens, shuffled.UnresolvedSpecimens);
            Assert.Equal(forward.InventoryHash, shuffled.InventoryHash);

            // Every field of a row, the carrier list included (record equality compares a list by reference).
            static string Describe(DirectSwiftSelfObservation row) =>
                (row with { NativeCall = row.NativeCall with { ParameterCarriers = [] } }) + "|" +
                string.Join(",", row.NativeCall.ParameterCarriers);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void AFileThatCannotBeRead_FailsTheScanWithTheFirstSuchFilesOwnError()
    {
        var directory = Directory.CreateTempSubdirectory("swiftself-reader-missing-");
        try
        {
            var present = Path.Combine(directory.FullName, "B.cs");
            File.WriteAllText(present, "namespace Sample; public class Holder { }");
            var firstMissing = Path.Combine(directory.FullName, "A.cs");
            var laterMissing = Path.Combine(directory.FullName, "C.cs");

            var error = Assert.Throws<FileNotFoundException>(() =>
                GeneratedSwiftCallReader.Scan([laterMissing, present, firstMissing], directory.FullName));
            Assert.Equal(firstMissing, error.FileName);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static GeneratedSwiftCallScanResult Scan(string source)
    {
        var directory = Directory.CreateTempSubdirectory("swiftself-reader-");
        try
        {
            var path = Path.Combine(directory.FullName, "Fixture.cs");
            File.WriteAllText(path, source);
            return GeneratedSwiftCallReader.Scan([path], directory.FullName);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
