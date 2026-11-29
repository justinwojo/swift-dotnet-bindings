// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection.PortableExecutable;
using Microsoft.Build.Framework;
using SwiftBindings.TransitionGate;

namespace SwiftBindings.Tasks;

/// <summary>
/// Refuses to build against a generated binding that the resolved <c>SwiftBindings.Runtime</c> will
/// not load (SWIFTBIND144): one whose module initializer passes <c>RuntimeContract.AssertCompatible</c>
/// an epoch outside the runtime's window, or one generated before that handshake existed. It also
/// refuses a binding package that asserts the development epoch 0 against a release runtime.
/// </summary>
/// <remarks>
/// NuGet keeps a binding package and the runtime it was packed against within one minor, but a
/// direct dependency on a newer runtime, a plain <c>Reference</c> to a binding assembly or a
/// <c>ProjectReference</c> diamond bypasses that, and the app then builds cleanly and throws
/// <c>SwiftRuntimeContractMismatchException</c> from the binding's module initializer when it loads,
/// on every engine. The window is read from the runtime assembly the build resolves
/// (<see cref="RuntimeContractCheck.ReadWindow"/>), and each binding's epoch from its module
/// initializer's IL, so for every binding the load gate refuses, the check refuses it too. The check
/// deliberately refuses one more case than the load gate: an assembly from a NuGet package
/// (<c>NuGetPackageId</c>) asserting epoch 0 while the runtime is a release
/// (<see cref="RuntimeContractCheck.PackagedDevelopmentEpochProblem"/>). The load gate accepts epoch 0
/// from anything, since an in-tree development build has it, but no published package should carry
/// it, and one that does (each Apple supplement before 11.0 that runs the handshake) opts out of
/// the handshake for good.
/// Project and plain references asserting epoch 0 are in-tree builds and are accepted. A runtime
/// that records no window (a reference assembly, or one from before the handshake), or a
/// development runtime, is not judged.
/// </remarks>
public sealed class SwiftRuntimeContractCheck : Microsoft.Build.Utilities.Task
{
    /// <summary>The diagnostic code of a binding the runtime will not load.</summary>
    public const string Code = "SWIFTBIND144";

    /// <summary>The compile references (<c>@(ReferencePath)</c>).</summary>
    public ITaskItem[] CompileReferences { get; set; } = [];

    /// <summary>The copy-local runtime assemblies (<c>@(ReferenceCopyLocalPaths)</c>), which win over a compile reference of the same name.</summary>
    public ITaskItem[] RuntimeReferences { get; set; } = [];

    public override bool Execute()
    {
        var byName = new Dictionary<string, ITaskItem>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in RuntimeReferences.Concat(CompileReferences))
        {
            var path = item.GetMetadata("FullPath");
            if (string.Equals(Path.GetExtension(path), ".dll", StringComparison.OrdinalIgnoreCase) && File.Exists(path))
                byName.TryAdd(Path.GetFileNameWithoutExtension(path), item);
        }
        if (!byName.TryGetValue("Swift.Runtime", out var runtime))
            return true;
        var window = RuntimeContractCheck.ReadWindow(File.ReadAllBytes(runtime.GetMetadata("FullPath")));
        if (window is null)
        {
            Log.LogMessage(MessageImportance.Low, "{0} records no runtime contract window, so the bindings' contract epochs are not checked.", runtime.GetMetadata("FullPath"));
            return true;
        }
        if (window.Version == 0)
        {
            Log.LogMessage(MessageImportance.Low, "{0} is a development build ({1}), which loads bindings of every contract epoch, so the bindings' contract epochs are not checked.",
                runtime.GetMetadata("FullPath"), window.PackageVersion);
            return true;
        }
        foreach (var item in byName.Values.OrderBy(i => i.GetMetadata("FullPath"), StringComparer.Ordinal))
        {
            var path = item.GetMetadata("FullPath");
            if (ReferenceEquals(item, runtime))
                continue;
            var contract = Read(path);
            var package = item.GetMetadata("NuGetPackageId");
            var project = item.GetMetadata("MSBuildSourceProjectFile");
            var origin = package.Length > 0 ? $"package {package} {item.GetMetadata("NuGetPackageVersion")}".TrimEnd()
                : project.Length > 0 ? $"project {Path.GetFileName(project)}"
                : $"reference {path}";
            // A package asserting the development epoch loads on every runtime unchecked; only the
            // build can refuse it. In-tree project and plain references keep the load gate's rule.
            if (package.Length > 0 && RuntimeContractCheck.PackagedDevelopmentEpochProblem(contract, window) is { } unversioned)
            {
                Log.LogError(null, Code, null, null, 0, 0, 0, 0, "{0}",
                    $"{Path.GetFileName(path)} ({origin}) {unversioned}. Use a version of {package} built with SwiftBindings.Sdk {Minor(window)}.");
                continue;
            }
            var problem = RuntimeContractCheck.Problem(contract, window);
            if (problem is null)
                continue;
            var remedy = package.Length > 0
                ? $"Use a version of {package} built with SwiftBindings.Sdk {Minor(window)}, or a SwiftBindings.Runtime of the version the package was built with."
                : $"Regenerate the binding with SwiftBindings.Sdk {Minor(window)} (a clean build of the binding project), or reference the SwiftBindings.Runtime it was generated with.";
            Log.LogError(null, Code, null, null, 0, 0, 0, 0, "{0}",
                $"{Path.GetFileName(path)} ({origin}) cannot load on this build's SwiftBindings.Runtime: {problem}. {remedy}");
        }
        return !Log.HasLoggedErrors;
    }

    private static string Minor(RuntimeContractWindow window) => $"{window.Version / 1000}.{window.Version % 1000}";

    /// <summary>
    /// What the assembly at <paramref name="path"/> records of its runtime contract, read in one pass
    /// over the file: an assembly that does not reference <c>Swift.Runtime</c> stops at its metadata.
    /// </summary>
    private static GeneratedRuntimeContract Read(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            using var pe = new PEReader(stream);
            return RuntimeContractCheck.ReadGenerated(pe);
        }
        catch (BadImageFormatException)
        {
            return new(false, []);
        }
    }
}
