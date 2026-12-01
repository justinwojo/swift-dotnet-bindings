// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System.Runtime.InteropServices;
using Xunit;

namespace BindingsGeneration.Tests;

public sealed class WrapperAvailabilityFixture : IDisposable
{
    public nint Handle { get; }

    public WrapperAvailabilityFixture()
    {
        if (OperatingSystem.IsMacOS())
        {
            var path = Path.Combine(AppContext.BaseDirectory, "libSwiftBindingsRuntime.dylib");
            Handle = NativeLibrary.Load(path);
        }
    }

    public void Dispose()
    {
        if (Handle != 0)
            NativeLibrary.Free(Handle);
    }
}

internal sealed class MacOSFactAttribute : FactAttribute
{
    public MacOSFactAttribute()
    {
        if (!OperatingSystem.IsMacOS())
            Skip = "Requires macOS Swift libraries.";
    }
}

internal sealed class MacOSTheoryAttribute : TheoryAttribute
{
    public MacOSTheoryAttribute()
    {
        if (!OperatingSystem.IsMacOS())
            Skip = "Requires macOS Swift libraries.";
    }
}
