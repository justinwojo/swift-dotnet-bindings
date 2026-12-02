// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

namespace BindingsGeneration;

/// <summary>
/// Discriminated union encoding the marshalled type of a P/Invoke parameter.
/// Replaces the previous string-encoded markers (e.g. "Existential:Container:Public",
/// "SimpleEnum:int:MyEnum") with type-safe variants that support pattern matching.
/// </summary>
public abstract record MarshalledType
{
    // Prevent external subclassing
    private MarshalledType() { }

    // --- Prefixed variants (carry structured data) ---

    /// <summary>Existential protocol type with container and public interface types.</summary>
    /// <remarks>
    /// <see cref="ProxyClassName"/> (init-only) carries the generator-emitted proxy class name when
    /// the generator knows which proxy wraps plain C# implementations of the interface. Call sites
    /// that marshal the value into a Swift existential use this to emit the auto-wrapping fallback
    /// (<c>GetOrCreate&lt;T&gt;(value, static v =&gt; new FooProxy(v))</c>). Null when no proxy exists
    /// (well-known types, "object" fallback, cross-module ObjC-only protocols).
    /// </remarks>
    public sealed record Existential(string ContainerType, string PublicType) : MarshalledType
    {
        public string? ProxyClassName { get; init; }

        /// <summary>
        /// True when this argument is a property setter's value and the storage behind it does not
        /// retain (<c>weak</c>/<c>unowned</c>), so the auto-wrap fallback must build a
        /// consumer-owned carrier. The call-argument renderer is handed only the parameter, never
        /// the owning member, so the sink's ownership has to ride along with the marshalled type.
        /// </summary>
        public bool ConsumerOwnsCarrier { get; init; }

        /// <summary>
        /// True when the callee RELEASES this argument — an initializer's value parameter or a
        /// setter's new value reached over an arm with no borrowing Swift frame in between. The
        /// container the call site renders inline otherwise aliases a <c>+1</c> somebody else owns
        /// (the auto-wrapped proxy's sole construction reference, or a Swift-vended proxy's stored
        /// bytes), so the callee's release takes a count that was never transferred.
        ///
        /// <para>Recorded on the marshalled type for the same reason
        /// <see cref="ConsumerOwnsCarrier"/> is: the call-argument renderer is handed only the
        /// parameter, never the owning member, so the callee's ownership convention has to ride
        /// along with the wire shape.</para>
        /// </summary>
        public bool HandedOverToCallee { get; init; }

        /// <summary>
        /// True when the single protocol behind this existential is class-constrained, so the value
        /// on the wire is the two-word <c>[classRef][witnessTable]</c> pair Swift passes in
        /// registers rather than the five-word opaque container.
        ///
        /// <para>Two consequences, both on the direct call: the declared parameter type is the
        /// two-word carrier (the opaque container would hand the callee a pointer to the caller's
        /// buffer where it expects the object), and an owned hand-over mints its +1 as a retain on
        /// word 0 — copying through the opaque existential value witness would read the words
        /// outside the pair as an inline payload and its type metadata. The bytes upstream of the
        /// call are still the opaque container, so the argument is narrowed at the boundary.</para>
        /// </summary>
        public bool ClassBoundArity1 { get; init; }

        /// <summary>
        /// True for <c>any Error</c>, which Swift boxes: the value on the wire is the one reference
        /// to the box, not a container. The declared parameter type is <c>IntPtr</c> and the
        /// argument is the box the container's first word holds (the opaque container passed by
        /// value would hand the callee the address of a managed copy where it reads the box). An
        /// owned hand-over retains the box, which is the count the callee releases.
        /// </summary>
        public bool BoxedError { get; init; }

        /// <summary>
        /// True for the opaque existential (<c>Any</c>, or markers only), which Swift takes by
        /// address on every route. The declared parameter type is <c>IntPtr</c> and the argument is
        /// the address of a container the <c>OpaqueExistentialArgument</c> lease boxed before the
        /// call (<see cref="DirectSwiftCallLowering.PassesOpaqueExistentialByAddress"/>); its four
        /// words passed by value would cross in registers.
        /// </summary>
        public bool OpaqueByAddress { get; init; }
    }

    /// <summary>Existential protocol type marshalled via ref (pointer) for @_cdecl wrappers.</summary>
    public sealed record CdeclExistential(string ContainerType, string PublicType) : MarshalledType;

    /// <summary>Simple C# enum backed by an underlying integer type.</summary>
    public sealed record SimpleEnum(string UnderlyingType, string EnumTypeName) : MarshalledType
    {
        /// <summary>
        /// The enum's <c>Require</c> method (<see cref="TypeRecord.CaseFloorGuard"/>), which the call
        /// argument passes the value through so a case floored above the running OS is refused before
        /// it reaches Swift; null when no case of the enum is floored above it.
        /// </summary>
        public string? CaseFloorGuard { get; init; }
    }

    /// <summary>ObjC bridged type (UIImage, etc.) marshalled via IntPtr + Handle.</summary>
    public sealed record ObjCBridged(string CSharpTypeName) : MarshalledType;

    /// <summary>Cdecl closure function pointer parameter.</summary>
    public sealed record CdeclClosureFuncPtr(string CallbackName, string SourceCsName) : MarshalledType;

    /// <summary>Cdecl closure context parameter.</summary>
    public sealed record CdeclClosureContext(string SourceCsName) : MarshalledType;

    /// <summary>Async+throwing closure context pointer.</summary>
    public sealed record AsyncThrowingContext(string ParamName) : MarshalledType;

    /// <summary>Async+throwing closure start function pointer.</summary>
    /// <remarks>
    /// <see cref="FuncPtrType"/> carries the per-arity <c>delegate* unmanaged[Cdecl]&lt;…&gt;</c>
    /// type. The 0-arg baseline is <c>&lt;IntPtr, IntPtr, IntPtr, IntPtr, void&gt;</c>;
    /// arg-bearing closures widen it with one ABI scalar/IntPtr per closure arg
    /// (see <see cref="BindingsGeneration.ClosureHandler.GetAsyncThrowingStartFunctionPointerType"/>).
    /// </remarks>
    public sealed record AsyncThrowingStartFunc(string CallbackName, string FuncPtrType) : MarshalledType;

    /// <summary>Native-remapped frozen type (e.g. SwiftData).</summary>
    public sealed record NativeRemappedFrozen(string SwiftWrapperType) : MarshalledType;

    /// <summary>Frozen struct with memory management requiring a .Buffer wrapper.</summary>
    public sealed record FrozenBuffer(string TypeName) : MarshalledType;

    /// <summary>Custom frozen struct passed as IntPtr (UnsafeRawPointer) in @_cdecl wrappers.
    /// Carries the public C# type name for wrapper signature, while P/Invoke uses IntPtr.</summary>
    public sealed record CdeclFrozenStruct(string CSharpTypeName) : MarshalledType;

    /// <summary>Tuple parameter passed as IntPtr (UnsafeRawPointer) in @_cdecl wrappers.
    /// ValueTuple has StructLayout.Auto which is incompatible with P/Invoke marshalling.
    /// Marshalling creates a buffer with elements at ABI offsets.</summary>
    public sealed record CdeclTuple(string CSharpTupleType) : MarshalledType;

    /// <summary>Pointer half of a split Swift.UnsafeRawBufferPointer or
    /// Swift.UnsafeMutableRawBufferPointer parameter. Public C# signature takes
    /// ReadOnlySpan&lt;byte&gt; (read-only) or Span&lt;byte&gt; (mutable); at the call site
    /// the span is pinned via <c>fixed (byte* {SourceCsName}PinnedPtr = {SourceCsName})</c>
    /// and the P/Invoke receives <c>(IntPtr){SourceCsName}PinnedPtr</c>. The C ABI is
    /// identical for both variants — the read-only/mutable distinction lives only on the
    /// Swift wrapper side (UnsafeRawPointer? vs UnsafeMutableRawPointer?). See
    /// The read-only/mutable distinction lives only on the Swift wrapper side.</summary>
    public sealed record RawBufferPtr(string SourceCsName) : MarshalledType;

    /// <summary>Length half of a split Swift.UnsafeRawBufferPointer or
    /// Swift.UnsafeMutableRawBufferPointer parameter. P/Invoke receives
    /// <c>(nint){SourceCsName}.Length</c>.</summary>
    public sealed record RawBufferLen(string SourceCsName) : MarshalledType;

    /// <summary>@convention(c) function pointer with full delegate* type string.</summary>
    public sealed record ConventionCFuncPtr(string FuncPtrType) : MarshalledType;

    /// <summary>SwiftSelf with typed generic parameter (e.g. SwiftSelf&lt;MyStruct&gt;).</summary>
    public sealed record SwiftSelfTyped(string InnerType) : MarshalledType;

    // --- Singleton variants (no data) ---

    /// <summary>Async callback void* parameter.</summary>
    public sealed record AsyncCallbackType : MarshalledType { public static readonly AsyncCallbackType Instance = new(); }

    /// <summary>Async error callback void* parameter.</summary>
    public sealed record AsyncErrorCallbackType : MarshalledType { public static readonly AsyncErrorCallbackType Instance = new(); }

    /// <summary>Async context void* parameter.</summary>
    public sealed record AsyncContextType : MarshalledType { public static readonly AsyncContextType Instance = new(); }

    /// <summary>Async task IntPtr parameter.</summary>
    public sealed record AsyncTaskType : MarshalledType { public static readonly AsyncTaskType Instance = new(); }

    /// <summary>Async cancellation-registry key — a monotonic Int64 distinct from the
    /// recyclable GCHandle context (see SwiftAsyncCancellation).</summary>
    public sealed record AsyncCancelKeyType : MarshalledType { public static readonly AsyncCancelKeyType Instance = new(); }

    /// <summary>Non-frozen struct/class as IntPtr (async path).</summary>
    public sealed record NonFrozenIntPtrType : MarshalledType { public static readonly NonFrozenIntPtrType Instance = new(); }

    /// <summary>Enum SafeHandle (complex enum, non-async).</summary>
    public sealed record EnumSafeHandleType : MarshalledType { public static readonly EnumSafeHandleType Instance = new(); }

    /// <summary>Native-remapped non-frozen type (URL as SafeHandle).</summary>
    public sealed record NativeRemappedNonFrozenType : MarshalledType { public static readonly NativeRemappedNonFrozenType Instance = new(); }

    /// <summary>Non-frozen struct/class as SafeHandle (sync path).</summary>
    public sealed record NonFrozenSafeHandleType : MarshalledType
    {
        public static readonly NonFrozenSafeHandleType Instance = new();

        /// <summary>
        /// True for a non-frozen STRUCT the callee consumes. Such a value is address-only across
        /// the ABI, and a callee that takes it <c>@in</c> owns the memory it is handed: it destroys
        /// it, moves out of it, or mutates it in place. So the argument is not the caller's own
        /// payload but an independent copy, held by a value hand-over lease declared before the
        /// call; the P/Invoke takes the copy's address as an <c>IntPtr</c>.
        ///
        /// <para>Recorded on the marshalled type because the call-argument renderer is handed only
        /// the parameter, never the owning member (the same reason
        /// <see cref="Existential.HandedOverToCallee"/> rides here).</para>
        /// </summary>
        public bool HandsOverCopy { get; init; }

        /// <summary>A consumed non-frozen struct, handed over as a copy (<see cref="HandsOverCopy"/>).</summary>
        public static readonly NonFrozenSafeHandleType ConsumedCopy = new() { HandsOverCopy = true };
    }

    /// <summary>Legacy SwiftClosureData parameter.</summary>
    public sealed record SwiftClosureLegacyType : MarshalledType { public static readonly SwiftClosureLegacyType Instance = new(); }

    /// <summary>Boolean with [MarshalAs(UnmanagedType.U1)] for P/Invoke.</summary>
    public sealed record BoolType : MarshalledType { public static readonly BoolType Instance = new(); }

    /// <summary>Untyped SwiftSelf parameter.</summary>
    public sealed record SwiftSelfUntypedType : MarshalledType { public static readonly SwiftSelfUntypedType Instance = new(); }

    // --- Catch-all ---

    /// <summary>Any C# type that needs no special marshalling treatment beyond its type name.</summary>
    public sealed record Simple(string CSharpType) : MarshalledType;

    // --- Convenience static factory methods for singletons ---

    public static readonly MarshalledType AsyncCallback = AsyncCallbackType.Instance;
    public static readonly MarshalledType AsyncErrorCallback = AsyncErrorCallbackType.Instance;
    public static readonly MarshalledType AsyncContext = AsyncContextType.Instance;
    public static readonly MarshalledType AsyncTask = AsyncTaskType.Instance;
    public static readonly MarshalledType AsyncCancelKey = AsyncCancelKeyType.Instance;
    public static readonly MarshalledType NonFrozenIntPtr = NonFrozenIntPtrType.Instance;
    public static readonly MarshalledType EnumSafeHandle = EnumSafeHandleType.Instance;
    public static readonly MarshalledType NativeRemappedNonFrozen = NativeRemappedNonFrozenType.Instance;
    public static readonly MarshalledType NonFrozenSafeHandle = NonFrozenSafeHandleType.Instance;
    public static readonly MarshalledType SwiftClosureLegacy = SwiftClosureLegacyType.Instance;
    public static readonly MarshalledType Bool = BoolType.Instance;
    public static readonly MarshalledType SwiftSelfUntyped = SwiftSelfUntypedType.Instance;

    /// <summary>
    /// Returns whether this type contains the AnyType placeholder, indicating
    /// the type could not be fully resolved.
    /// </summary>
    public bool ContainsAnyTypePlaceholder()
    {
        var anyTypeName = TypeDatabaseExtensions.AnyType.CSharpTypeName.FullyQualifiedName;
        return this is Simple(var csharpType) && csharpType.Contains(anyTypeName);
    }

    /// <summary>
    /// Gets the primary C# type name string for use in wrapper/public API contexts.
    /// For Simple types this is the inner type name; for structured types this returns
    /// the public-facing type name (e.g., enum name for SimpleEnum, interface type for Existential).
    /// </summary>
    public string PublicTypeName => this switch
    {
        Existential(_, var publicType) => publicType,
        CdeclExistential(_, var publicType) => publicType,
        SimpleEnum(_, var enumTypeName) => enumTypeName,
        ObjCBridged(var csTypeName) => csTypeName,
        NativeRemappedFrozen(var swiftWrapperType) => swiftWrapperType,
        FrozenBuffer(var typeName) => typeName + ".Buffer",
        CdeclFrozenStruct(var csharpTypeName) => csharpTypeName,
        CdeclTuple(var tupleType) => tupleType,
        ConventionCFuncPtr(var funcPtrType) => funcPtrType,
        SwiftSelfTyped(var innerType) => $"SwiftSelf<{innerType}>",
        BoolType => "bool",
        SwiftSelfUntypedType => "SwiftSelf",
        NonFrozenSafeHandleType => "SafeHandle",
        SwiftClosureLegacyType => "SwiftClosureData",
        NonFrozenIntPtrType => "IntPtr",
        EnumSafeHandleType => "IntPtr",
        AsyncCallbackType => "void*",
        AsyncErrorCallbackType => "void*",
        AsyncContextType => "void*",
        AsyncTaskType => "IntPtr",
        NativeRemappedNonFrozenType => "SafeHandle",
        CdeclClosureFuncPtr => "IntPtr",
        CdeclClosureContext => "IntPtr",
        AsyncThrowingContext => "IntPtr",
        AsyncThrowingStartFunc(_, var funcPtrType) => funcPtrType,
        RawBufferPtr => "IntPtr",
        RawBufferLen => "nint",
        Simple(var csharpType) => csharpType,
        _ => "unknown"
    };
}
