// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System.Runtime.CompilerServices;

namespace SbCrossInit.Fixture;

// Compiled into the generated binding's assembly beside the generated module initializer. The C#
// compiler folds every [ModuleInitializer] of an assembly into the one module constructor, so this
// line prints exactly when the generated registrations run, and where it lands among the consumer's
// lines shows what ran them (nuke binding-tests --mono-crossinit).
static class ModuleInitializerMarker
{
#pragma warning disable CA2255 // A binding's own module initializer is the subject of the fixture.
    [ModuleInitializer]
    internal static void Ran()
#pragma warning restore CA2255
    {
        Console.WriteLine("XINIT binding-module-initializer-ran");
        Console.Out.Flush();
    }
}
