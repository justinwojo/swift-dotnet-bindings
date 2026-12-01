// Copyright (c) Microsoft Corporation. All rights reserved.
// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System.Diagnostics;
using Xunit;

namespace Swift.Bindings.Tests.SdkTests;

/// <summary>
/// Compile-smoke tests that verify representative generated C# patterns compile
/// successfully against the real Swift.Runtime.dll. These catch API mismatches
/// like P14-3 (handle.Pointer → handle.Handle) and P14-6 (.Payload on ObjC-rooted types)
/// that string-pattern unit tests miss.
///
/// Gap addressed: V3 (compile-smoke), V5 (runtime API compatibility).
/// </summary>
public class CompileSmokeTests : IDisposable
{
    private readonly string _tempDir;
    private static readonly string RepoRoot = FindRepoRoot();
    private static readonly string RuntimeDll = Path.Combine(
        RepoRoot, "src", "Swift.Runtime", "src", "bin", "Debug", "net10.0-ios", "Swift.Runtime.dll");

    private const string CommonUsings = @"
#nullable enable
using System;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Swift;
using Swift;
using Swift.Runtime;
using Swift.Runtime.InteropServices;
";

    public CompileSmokeTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "compile-smoke-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    private static void RequireRuntimeDll()
    {
        Assert.True(File.Exists(RuntimeDll),
            $"Swift.Runtime.dll not found at {RuntimeDll}. Build the runtime first: dotnet build src/Swift.Runtime/src");
    }

    static string MakeSwiftClassBody(string typeName)
    {
        return @"
    static nuint _payloadSize = 8;
    [EditorBrowsable(EditorBrowsableState.Never)]
    SwiftSafeHandle<" + typeName + @"> _payload = SwiftSafeHandle<" + typeName + @">.Zero;
    [EditorBrowsable(EditorBrowsableState.Never)]
    public SwiftSafeHandle<" + typeName + @"> Payload => _payload;
    IntPtr ISwiftObject.SwiftHandle => _payload.DangerousGetHandle();

    public void Dispose()
    {
        _payload.Dispose();
        GC.SuppressFinalize(this);
    }

    " + typeName + @"(SwiftHandle handle)
    {
        _payload = new SwiftSafeHandle<" + typeName + @">(handle);
    }

    protected " + typeName + @"(SwiftInheritanceChain _swiftObject) { }

    [DllImport(""/tmp/test.dylib"", EntryPoint = ""test_meta"")]
    internal static extern TypeMetadata PInvoke_getMetadata();

    static TypeMetadata ISwiftObject.GetTypeMetadata() => PInvoke_getMetadata();

    [EditorBrowsable(EditorBrowsableState.Never)]
    static ISwiftObject ISwiftObject.NewFromPayload(IntPtr handle)
    {
        return new " + typeName + @"(handle);
    }

    static global::Swift.Runtime.PayloadConstructionSemantics ISwiftObject.PayloadConstructionSemantics
        => global::Swift.Runtime.PayloadConstructionSemantics.Adopt;

    static ProtocolConformanceDescriptor ISwiftObject.GetProtocolConformanceDescriptor<TProtocol>()
        where TProtocol : class
    {
        throw new NotSupportedException();
    }

    [EditorBrowsable(EditorBrowsableState.Never)]
    unsafe int ISwiftObject.MarshalToSwift(ref Span<byte> swiftDestSpan)
    {
        nint payload = _payload.DangerousGetHandle();
        MemoryMarshal.Write(swiftDestSpan, in payload);
        return sizeof(nint);
    }
";
    }

    /// <summary>
    /// Verifies that a Swift class with SwiftSafeHandle uses correct boilerplate.
    /// Regression guard for P14-3 (handle.Handle vs handle.Pointer).
    /// </summary>
    [Fact]
    [Trait("Category", "CompileSmoke")]
    [Trait("Category", "Regression")]
    public void SwiftClass_HandleBoilerplate_Compiles()
    {
        RequireRuntimeDll();

        var code = CommonUsings + @"
namespace TestModule
{
    public class TestClass : ISwiftObject, IDisposable
    {
" + MakeSwiftClassBody("TestClass") + @"
    }
}
";

        AssertCompiles(code, "SwiftClass_HandleBoilerplate");
    }

    /// <summary>
    /// Verifies ObjC-rooted class uses .Handle (not .Payload.DangerousGetHandle()).
    /// Regression guard for P14-6 and P14-11.
    /// </summary>
    [Fact]
    [Trait("Category", "CompileSmoke")]
    [Trait("Category", "Regression")]
    public void ObjCRootedClass_HandleProperty_Compiles()
    {
        RequireRuntimeDll();

        var code = CommonUsings + @"
namespace TestModule
{
    public class ObjCRootedType : Foundation.NSObject, ISwiftObject
    {
        private ObjCRootedType(SwiftHandle handle) : base((ObjCRuntime.NativeHandle)handle.Handle)
        {
            DangerousRelease();
        }

        [DllImport(""/tmp/test.dylib"", EntryPoint = ""test_meta"")]
        internal static extern TypeMetadata PInvoke_getMetadata();

        static TypeMetadata ISwiftObject.GetTypeMetadata() => PInvoke_getMetadata();

        [EditorBrowsable(EditorBrowsableState.Never)]
        static ISwiftObject ISwiftObject.NewFromPayload(IntPtr handle)
        {
            return new ObjCRootedType(handle);
        }

        static global::Swift.Runtime.PayloadConstructionSemantics ISwiftObject.PayloadConstructionSemantics
            => global::Swift.Runtime.PayloadConstructionSemantics.Adopt;

        static ProtocolConformanceDescriptor ISwiftObject.GetProtocolConformanceDescriptor<TProtocol>()
            where TProtocol : class
        {
            throw new NotSupportedException();
        }

        [EditorBrowsable(EditorBrowsableState.Never)]
        unsafe int ISwiftObject.MarshalToSwift(ref Span<byte> swiftDestSpan)
        {
            nint payload = this.Handle.Handle;
            MemoryMarshal.Write(swiftDestSpan, in payload);
            return sizeof(nint);
        }
    }
}
";

        AssertCompiles(code, "ObjCRootedClass_HandleProperty");
    }

    /// <summary>
    /// Verifies simple enum (BX2) with extension methods compiles.
    /// Regression guard for P14-5.
    /// </summary>
    [Fact]
    [Trait("Category", "CompileSmoke")]
    [Trait("Category", "Regression")]
    public void SimpleEnum_WithExtensions_Compiles()
    {
        RequireRuntimeDll();

        var code = CommonUsings + @"
namespace TestModule
{
    public enum Priority : long
    {
        Low = 0,
        Normal = 1,
        High = 2,
    }

    public static class PriorityExtensions
    {
        [DllImport(""/tmp/test.dylib"", EntryPoint = ""test"")]
        private static extern long PInvoke_GetRawValue(long self);

        public static long GetRawValue(this Priority self)
        {
            return PInvoke_GetRawValue((long)self);
        }
    }
}
";

        AssertCompiles(code, "SimpleEnum_WithExtensions");
    }

    /// <summary>
    /// Verifies Optional&lt;ObjCRootedType&gt; pattern compiles (nullable pointer ABI).
    /// Regression guard for P14-4.
    /// </summary>
    [Fact]
    [Trait("Category", "CompileSmoke")]
    [Trait("Category", "Regression")]
    public void OptionalObjCRooted_NullablePattern_Compiles()
    {
        RequireRuntimeDll();

        var code = CommonUsings + @"
namespace TestModule
{
    public class ObjCClass : Foundation.NSObject, ISwiftObject
    {
        private ObjCClass(SwiftHandle handle) : base((ObjCRuntime.NativeHandle)handle.Handle)
        {
            DangerousRelease();
        }

        [DllImport(""/tmp/test.dylib"", EntryPoint = ""test_meta"")]
        internal static extern TypeMetadata PInvoke_getMetadata();
        static TypeMetadata ISwiftObject.GetTypeMetadata() => PInvoke_getMetadata();
        [EditorBrowsable(EditorBrowsableState.Never)]
        static ISwiftObject ISwiftObject.NewFromPayload(IntPtr handle) => new ObjCClass(handle);
        static global::Swift.Runtime.PayloadConstructionSemantics ISwiftObject.PayloadConstructionSemantics
            => global::Swift.Runtime.PayloadConstructionSemantics.Adopt;
        static ProtocolConformanceDescriptor ISwiftObject.GetProtocolConformanceDescriptor<TProtocol>()
            where TProtocol : class => throw new NotSupportedException();
        [EditorBrowsable(EditorBrowsableState.Never)]
        unsafe int ISwiftObject.MarshalToSwift(ref Span<byte> swiftDestSpan)
        {
            nint payload = this.Handle.Handle;
            MemoryMarshal.Write(swiftDestSpan, in payload);
            return sizeof(nint);
        }
    }

    public class Container : ISwiftObject, IDisposable
    {
" + MakeSwiftClassBody("Container") + @"

        [DllImport(""/tmp/test.dylib"", EntryPoint = ""test_get"")]
        private static extern IntPtr PInvoke_GetOptionalObjC(IntPtr self);

        public virtual ObjCClass? OptionalProperty
        {
            get
            {
                var result = PInvoke_GetOptionalObjC(_payload.DangerousGetHandle());
                if (result == IntPtr.Zero) return null;
                return (ObjCClass)SwiftMarshal.MarshalFromSwift<ObjCClass>(result);
            }
        }
    }
}
";

        AssertCompiles(code, "OptionalObjCRooted_NullablePattern");
    }

    /// <summary>
    /// Verifies cross-module type reference compiles when assembly reference is provided.
    /// Regression guard for P14-7.
    /// </summary>
    [Fact]
    [Trait("Category", "CompileSmoke")]
    [Trait("Category", "Regression")]
    public void CrossModuleReference_WithAssemblyRef_Compiles()
    {
        RequireRuntimeDll();

        var coreCode = CommonUsings + @"
namespace CoreModule
{
    public class CoreType : ISwiftObject, IDisposable
    {
" + MakeSwiftClassBody("CoreType") + @"
    }
}
";

        var coreDll = CompileToTemp(coreCode, "CoreModule");

        var dependentCode = CommonUsings + @"
namespace DependentModule
{
    public class DependentType : ISwiftObject, IDisposable
    {
" + MakeSwiftClassBody("DependentType") + @"

        [DllImport(""/tmp/test.dylib"", EntryPoint = ""test_get"")]
        private static extern IntPtr PInvoke_GetCore(IntPtr self);

        public virtual CoreModule.CoreType GetCore()
        {
            var result = PInvoke_GetCore(_payload.DangerousGetHandle());
            return (CoreModule.CoreType)SwiftMarshal.MarshalFromSwift<CoreModule.CoreType>(result);
        }
    }
}
";

        AssertCompiles(dependentCode, "CrossModuleDependent", additionalRefs: new string[] { coreDll });
    }

    /// <summary>
    /// Verifies protocol proxy pattern compiles.
    /// </summary>
    [Fact]
    [Trait("Category", "CompileSmoke")]
    public void ProtocolProxy_Compiles()
    {
        RequireRuntimeDll();

        var code = CommonUsings + @"
namespace TestModule
{
    public interface ITestProtocol
    {
        string Name { get; }
    }

    public class TestProtocolProxy : ITestProtocol, ISwiftObject, IDisposable
    {
" + MakeSwiftClassBody("TestProtocolProxy") + @"

        [DllImport(""/tmp/test.dylib"", EntryPoint = ""test_get"")]
        private static extern IntPtr PInvoke_GetName(IntPtr self);

        public string Name
        {
            get
            {
                var result = PInvoke_GetName(_payload.DangerousGetHandle());
                return SwiftMarshal.MarshalFromSwift<SwiftString>(result).ToString();
            }
        }
    }
}
";

        AssertCompiles(code, "ProtocolProxy");
    }

    /// <summary>
    /// Verifies OptionSet (RawRepresentable) pattern with GetHashCode compiles.
    /// Regression guard for P14-8.
    /// </summary>
    [Fact]
    [Trait("Category", "CompileSmoke")]
    [Trait("Category", "Regression")]
    public void OptionSet_GetHashCode_Compiles()
    {
        RequireRuntimeDll();

        var code = CommonUsings + @"
namespace TestModule
{
    public class CacheOptions : ISwiftObject, IDisposable
    {
" + MakeSwiftClassBody("CacheOptions") + @"

        [DllImport(""/tmp/test.dylib"", EntryPoint = ""test_raw"")]
        private static extern nuint PInvoke_GetRawValue(IntPtr self);

        public nuint RawValue => PInvoke_GetRawValue(_payload.DangerousGetHandle());

        public override int GetHashCode() => RawValue.GetHashCode();
    }
}
";

        AssertCompiles(code, "OptionSet_GetHashCode");
    }

    /// <summary>
    /// Verifies xcframework-mode metadata accessor pattern compiles:
    /// Cdecl P/Invoke returning TypeMetadata (blittable struct wrapping IntPtr).
    /// Regression guard for Sub-phase B metadata wrapper changes in
    /// TypeHandlerHelpers.cs, ClassHandler.cs, EnumISwiftObjectMethodWriter.cs.
    /// </summary>
    [Fact]
    [Trait("Category", "CompileSmoke")]
    [Trait("Category", "Regression")]
    public void XcframeworkMode_MetadataAccessor_Compiles()
    {
        RequireRuntimeDll();

        // The generated code uses LibraryImport + partial, which requires the
        // containing class to also be partial. This matches real output.
        var code = CommonUsings + @"
namespace TestModule
{
    public partial class TestType : ISwiftObject, IDisposable
    {
        static nuint _payloadSize = 8;
        [EditorBrowsable(EditorBrowsableState.Never)]
        SwiftSafeHandle<TestType> _payload = SwiftSafeHandle<TestType>.Zero;
        [EditorBrowsable(EditorBrowsableState.Never)]
        public SwiftSafeHandle<TestType> Payload => _payload;
        IntPtr ISwiftObject.SwiftHandle => _payload.DangerousGetHandle();

        public void Dispose()
        {
            _payload.Dispose();
            GC.SuppressFinalize(this);
        }

        TestType(SwiftHandle handle)
        {
            _payload = new SwiftSafeHandle<TestType>(handle);
        }

        protected TestType(SwiftInheritanceChain _swiftObject) { }

        // Xcframework mode: Cdecl P/Invoke returning TypeMetadata directly
        [UnmanagedCallConv(CallConvs = new Type[] { typeof(CallConvCdecl) })]
        [LibraryImport(""test_wrapper"", EntryPoint = ""SBW_GetMetadata_Test_TestType_ABCD1234"")]
        internal static partial TypeMetadata PInvoke_getMetadata();

        static TypeMetadata ISwiftObject.GetTypeMetadata() => PInvoke_getMetadata();

        [EditorBrowsable(EditorBrowsableState.Never)]
        static ISwiftObject ISwiftObject.NewFromPayload(IntPtr handle)
        {
            return new TestType(handle);
        }

        static global::Swift.Runtime.PayloadConstructionSemantics ISwiftObject.PayloadConstructionSemantics
            => global::Swift.Runtime.PayloadConstructionSemantics.Adopt;

        static ProtocolConformanceDescriptor ISwiftObject.GetProtocolConformanceDescriptor<TProtocol>()
            where TProtocol : class
        {
            throw new NotSupportedException();
        }

        [EditorBrowsable(EditorBrowsableState.Never)]
        unsafe int ISwiftObject.MarshalToSwift(ref Span<byte> swiftDestSpan)
        {
            nint payload = _payload.DangerousGetHandle();
            MemoryMarshal.Write(swiftDestSpan, in payload);
            return sizeof(nint);
        }
    }
}
";

        AssertCompiles(code, "XcframeworkMode_MetadataAccessor");
    }

    // --- Helpers ---

    private void AssertCompiles(string code, string projectName, string[] additionalRefs = default) =>
        CompileToTemp(code, projectName, additionalRefs);

    private string CompileToTemp(string code, string projectName, string[] additionalRefs = default)
    {
        var projectDirectory = Directory.CreateDirectory(Path.Combine(_tempDir, projectName)).FullName;
        File.WriteAllText(Path.Combine(projectDirectory, projectName + ".cs"), code);
        var references = new[] { RuntimeDll }.Concat(additionalRefs ?? []);
        var referenceItems = string.Join("\n", references.Select(path =>
            new System.Xml.Linq.XElement("Reference",
                new System.Xml.Linq.XAttribute("Include", Path.GetFileNameWithoutExtension(path)),
                new System.Xml.Linq.XElement("HintPath", path))));
        var projectPath = Path.Combine(projectDirectory, projectName + ".csproj");
        File.WriteAllText(projectPath, $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <OutputType>Library</OutputType>
                <TargetFramework>net10.0-ios</TargetFramework>
                <SupportedOSPlatformVersion>15.0</SupportedOSPlatformVersion>
                <AllowUnsafeBlocks>true</AllowUnsafeBlocks>
                <Nullable>enable</Nullable>
                <NoWarn>0169;CA1420</NoWarn>
                <EnableDefaultCompileItems>false</EnableDefaultCompileItems>
              </PropertyGroup>
              <ItemGroup>
                <AssemblyAttribute Include="System.Runtime.CompilerServices.DisableRuntimeMarshallingAttribute" />
                <Compile Include="{projectName}.cs" />
                {referenceItems}
              </ItemGroup>
            </Project>
            """);

        var build = RunProcess("dotnet", $"build \"{projectPath}\" -c Debug -v quiet");
        Assert.True(build.ExitCode == 0, $"Build failed for {projectName}:\n{build.StdErr}\n{build.StdOut}");
        var assembly = Path.Combine(projectDirectory, "bin", "Debug", "net10.0-ios", projectName + ".dll");
        Assert.True(File.Exists(assembly), $"Build emitted no assembly for {projectName}: {assembly}");
        return assembly;
    }

    private static (int ExitCode, string StdOut, string StdErr) RunProcess(string fileName, string arguments)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            Arguments = arguments,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        using var process = Process.Start(psi)!;
        var stdOut = process.StandardOutput.ReadToEnd();
        var stdErr = process.StandardError.ReadToEnd();
        if (!process.WaitForExit(60_000))
        {
            process.Kill(entireProcessTree: true);
            return (-1, stdOut, "Process timed out after 60s and was killed");
        }
        return (process.ExitCode, stdOut, stdErr);
    }

    private static string FindRepoRoot()
    {
        var dir = AppContext.BaseDirectory;
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir, "SwiftBindings.sln")))
                return dir;
            dir = Path.GetDirectoryName(dir);
        }
        return AppContext.BaseDirectory;
    }
}
