// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System.Runtime.CompilerServices;

namespace Swift.Runtime;

/// <summary>
/// Runs the module initializers that register a type in the runtime's registries, for a registry
/// lookup that missed.
/// </summary>
/// <remarks>
/// <para>
/// A binding's generated module initializer is what registers its types: simple-enum metadata
/// (<see cref="TypeMetadata.RegisterMetadata"/>), case codecs (<see cref="SimpleEnumCaseCodecs"/>),
/// conformance symbols, protocol proxies. A runtime runs a module's initializer before code in that
/// module first runs, which a type's use from another module does not imply. A C# enum has no code
/// at all: another binding that returns it in an array or an optional, or asks for its conformance,
/// never calls into the enum's module, and Mono then never runs that module's initializer. The
/// lookup misses for the life of the process, though the registration it needs is one call away.
/// </para>
/// <para>
/// So a registry that misses runs the initializer of each module that could have registered the
/// type, and looks again. That is the type's own module and, for a constructed generic, the modules
/// of its type arguments: a binding registers a runtime generic
/// closed over its own types (<c>SwiftObjectKey&lt;TIdentity&gt;</c>) under the runtime's module.
/// <see cref="RuntimeHelpers.RunModuleConstructor"/> does nothing once an initializer has run, and
/// waits for one another thread is running, so a caller that returns from here sees every
/// registration those initializers make. The one exception is a lookup made from inside the very
/// initializer it would run, on the same thread: that call returns at once, as a runtime's nested
/// type initialization does, and the lookup sees only what the initializer has registered so far.
/// </para>
/// <para>
/// An initializer that throws is not swallowed: the binding failed to load (its runtime contract
/// check refused it), which a registry miss must not turn into a silently wrong answer. The
/// exception escapes to the registry, which either lets it escape too or, where its own contract is
/// to report a failure's cause (<see cref="TypeMetadata.GetTypeMetadataOrThrow{T}"/>), reports it.
/// </para>
/// </remarks>
internal static class OwningModuleInitializers
{
    /// <summary>
    /// Runs the module initializer of <paramref name="type"/>'s module and of the module of every
    /// type it is constructed from.
    /// </summary>
    /// <exception cref="TypeInitializationException">One of those initializers threw.</exception>
    internal static void Run(Type type)
    {
        ArgumentNullException.ThrowIfNull(type);
        if (type.IsGenericParameter)
            return;

        // Once an initializer has run, running it again is a check, so a module that appears more
        // than once in the type is not worth tracking.
        RuntimeHelpers.RunModuleConstructor(type.Module.ModuleHandle);
        if (type.IsConstructedGenericType)
        {
            foreach (var argument in type.GenericTypeArguments)
                Run(argument);
        }
    }
}
