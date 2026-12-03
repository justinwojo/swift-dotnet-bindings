// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System;
using System.ComponentModel;
using System.Runtime.InteropServices;

#nullable enable

namespace Swift.Runtime;

/// <summary>
/// A bare <c>Any</c> (or marker-only, such as <c>any Sendable</c>) argument boxed into native
/// memory for a direct Swift-convention call, which takes the opaque existential by address.
/// </summary>
/// <remarks>
/// <para>Swift passes an opaque existential indirectly whatever its size: the caller hands over the
/// address of a four-word <see cref="ExistentialContainer0"/>. The managed Swift calling convention
/// would pass a four-word struct in registers, so generated code boxes the value here and passes
/// <see cref="Pointer"/>.</para>
///
/// <para>The box holds the +1 <see cref="ExistentialContainer0.Box(object)"/> makes. A borrowing
/// callee leaves it in place, and disposal destroys it. A consuming callee (an initializer's value,
/// a setter's new value) takes it: generated code calls <see cref="Complete"/> straight after the
/// P/Invoke returns, including a Swift error return, and disposal then only frees the memory. A
/// throw before native entry destroys the box either way.</para>
/// </remarks>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed unsafe class OpaqueExistentialArgument : IDisposable
{
    private void* _buffer;
    private bool _transferred;
    // 0 = live, 1 = disposed. Dispose claims the release with one atomic exchange, so of two
    // Disposes (two threads, or one re-entered from the release) exactly one releases.
    private int _disposeState;

    private OpaqueExistentialArgument(void* buffer) => _buffer = buffer;

    /// <summary>Boxes <paramref name="value"/> into native memory the call passes by address.</summary>
    /// <param name="value">The argument: a primitive, a string, or a generated Swift type.</param>
    public static OpaqueExistentialArgument Begin(object value)
    {
        void* buffer = NativeMemory.Alloc((nuint)sizeof(ExistentialContainer0));
        try
        {
            *(ExistentialContainer0*)buffer = ExistentialContainer0.Box(value);
        }
        catch
        {
            NativeMemory.Free(buffer);
            throw;
        }
        return new OpaqueExistentialArgument(buffer);
    }

    /// <summary>The address of the boxed container.</summary>
    public IntPtr Pointer
        => _buffer != null ? (IntPtr)_buffer : throw new ObjectDisposedException(nameof(OpaqueExistentialArgument));

    /// <summary>Records that the callee consumed the container.</summary>
    public void Complete() => _transferred = true;

    /// <summary>Destroys the container unless the callee consumed it, then frees the memory. Idempotent.</summary>
    public void Dispose()
    {
        if (System.Threading.Interlocked.Exchange(ref _disposeState, 1) != 0)
            return;
        var buffer = _buffer;
        _buffer = null;
        if (buffer == null)
            return;
        ExistentialContainerFactory.DestroyAndFreeExistential(buffer, 0, owns: !_transferred);
    }
}
