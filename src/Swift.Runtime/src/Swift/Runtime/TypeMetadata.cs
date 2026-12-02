// Copyright (c) Microsoft Corporation.
// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace Swift.Runtime;

/// <summary>
/// Flags used to describe types
/// </summary>
[Flags]
public enum TypeMetadataFlags
{
    None = 0,
    /// <summary>
    /// The metadata is not an actual type
    /// </summary>
    IsNonType = 0x400,
    /// <summary>
    /// The metadata doesn't live on the heap
    /// </summary>
    IsNonHeap = 0x200,
    /// <summary>
    /// The type is private to the runtime
    /// </summary>
    IsRuntimePrivate = 0x100,
}

/// <summary>
/// The type represented by the metadata
/// </summary>
public enum TypeMetadataKind
{
    /// <summary>
    /// None - errror
    /// </summary>
    None = 0,
    /// <summary>
    /// The metadata represents a struct
    /// </summary>
    Struct = 0 | TypeMetadataFlags.IsNonHeap,
    /// <summary>
    /// The metadata represents an enum
    /// </summary>
    Enum = 1 | TypeMetadataFlags.IsNonHeap,
    /// <summary>
    /// The metadata represents an optional type
    /// </summary>
    Optional = 2 | TypeMetadataFlags.IsNonHeap,
    /// <summary>
    /// The metadata represents an non-swift class
    /// </summary>
    ForeignClass = 3 | TypeMetadataFlags.IsNonHeap,
    /// <summary>
    /// The metadata represents a foreign reference type
    /// </summary>
    ForeignReferenceType = 4 | TypeMetadataFlags.IsNonHeap,
    /// <summary>
    /// The metadata represents an opaque type
    /// </summary>
    Opaque = 0 | TypeMetadataFlags.IsRuntimePrivate | TypeMetadataFlags.IsNonHeap,
    /// <summary>
    /// The metadata represents a tuple
    /// </summary>
    Tuple = 1 | TypeMetadataFlags.IsRuntimePrivate | TypeMetadataFlags.IsNonHeap,
    /// <summary>
    /// The metadata represents a closure/function
    /// </summary>
    Function = 2 | TypeMetadataFlags.IsRuntimePrivate | TypeMetadataFlags.IsNonHeap,
    /// <summary>
    /// The metadata represents a protocol
    /// </summary>
    Existential = 3 | TypeMetadataFlags.IsRuntimePrivate | TypeMetadataFlags.IsNonHeap,
    /// <summary>
    /// The metadata represents a type of a TypeMetadata type
    /// </summary>
    Metatype = 4 | TypeMetadataFlags.IsRuntimePrivate | TypeMetadataFlags.IsNonHeap,
    /// <summary>
    /// The metadata represents an Objective C wrapper
    /// </summary>
    ObjCClassWrapper = 5 | TypeMetadataFlags.IsRuntimePrivate | TypeMetadataFlags.IsNonHeap,
    /// <summary>
    /// The metadata represents a type of an existential container
    /// </summary>
    ExistentialMetatype = 6 | TypeMetadataFlags.IsRuntimePrivate | TypeMetadataFlags.IsNonHeap,
    /// <summary>
    /// The metadata represents an extended existential type
    /// </summary>
    ExtendedExistential = 7 | TypeMetadataFlags.IsRuntimePrivate | TypeMetadataFlags.IsNonHeap,
    /// <summary>
    /// The metadata represents the type Builtin.FixedArray
    /// </summary>
    FixedArray = 8 | TypeMetadataFlags.IsRuntimePrivate | TypeMetadataFlags.IsNonHeap,
    /// <summary>
    /// The metadata represents a heap local variable
    /// </summary>
    HeapLocalVariable = 0 | TypeMetadataFlags.IsNonType,
    /// <summary>
    /// The metadata represents a generic heap local variable
    /// </summary>
    HeapGenericLocalVariable = 0 | TypeMetadataFlags.IsNonType | TypeMetadataFlags.IsRuntimePrivate,
    /// <summary>
    /// The metadata represents an error
    /// </summary>
    ErrorObject = 1 | TypeMetadataFlags.IsNonType | TypeMetadataFlags.IsRuntimePrivate,
    /// <summary>
    /// The metadata represents a heap-allocated task
    /// </summary>
    Task = 2 | TypeMetadataFlags.IsNonType | TypeMetadataFlags.IsRuntimePrivate,
    /// <summary>
    /// The metadata represents a non-task async job
    /// </summary>
    Job = 3 | TypeMetadataFlags.IsNonType | TypeMetadataFlags.IsRuntimePrivate,
    // Swift source code says that for fixed values, this will never exceed 0x7ff,
    // but all class types will be 0x800 and above
    /// <summary>
    /// The metadata represents a class
    /// </summary>
    Class = 0x800
}

/// <summary>
/// Represents the possible values for a TypeMetadataRequest
/// </summary>
[Flags]
public enum TypeMetadataRequest
{
    Complete = 0,
    NonTransitiveComplete = 1,
    LayoutComplete = 0x3f,
    Abstract = 0xff,
    IsNotBlocking = 0x100,
}


/// <summary>
/// Represents the type metadata for a Swift type
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public readonly struct TypeMetadata : IEquatable<TypeMetadata>
{
    private readonly IntPtr handle;
    public IntPtr Handle => handle;

    static TypeMetadata()
    {
        cache = new TypeMetadataCache(KnownMetadata());
    }

    /// <summary>
    /// An empty/invalid TypeMetadata object
    /// </summary>
    public readonly static TypeMetadata Zero = default(TypeMetadata);

    /// <summary>
    /// Construct a TypeMetadata object
    /// </summary>
    /// <param name="handle">The handle for the type</param>
    TypeMetadata(IntPtr handle)
    {
        this.handle = handle;
    }

    /// <summary>
    /// Creates a TypeMetadata from a raw handle pointer.
    /// Used by generated bindings that obtain metadata via @_cdecl wrappers returning IntPtr.
    /// </summary>
    public static TypeMetadata FromHandle(IntPtr handle) => new TypeMetadata(handle);

    /// <summary>
    /// Returns true if and only if the TypeMetadata is valid.
    /// </summary>
    public bool IsValid => handle != IntPtr.Zero;

    /// <summary>
    /// Throws a catchable <see cref="PlatformNotSupportedException"/> when the metadata handle is
    /// null. Post-availability-guard, the dominant cause is an OS-gated type whose metadata accessor
    /// was weak-linked and resolved to null on an OS below the type's floor; a registration failure
    /// is the only other way to get here. Either way the metadata is unreadable, so every reader
    /// (<see cref="Kind"/>, the <see cref="ValueWitnessTable"/>, and the Size/Stride/Alignment that
    /// route through it) surfaces the SAME actionable exception rather than a bare
    /// NullReferenceException (which reads like an internal bug) or a native segfault from
    /// dereferencing a null pointer.
    /// </summary>
    /// <exception cref="PlatformNotSupportedException"></exception>
    void ThrowOnInvalid()
    {
        if (!IsValid)
            throw new PlatformNotSupportedException(
                "Swift type metadata is null. The Swift type is likely unavailable on the current " +
                "OS version (its metadata accessor was weak-linked and resolved to null), or the " +
                "type failed to register; its metadata cannot be read.");
    }

    // This comes from the Swift ABI documentation - https://github.com/swiftlang/swift/blob/23e3f5f5de2ed046f3183264589be1f9a54f7e1e/include/swift/ABI/MetadataValues.h#L117
    const long kMaxDiscriminator = 0x7ff;

    /// <summary>
    /// Returns the kind of this TypeMetadata
    /// </summary>
    public TypeMetadataKind Kind
    {
        get
        {
            ThrowOnInvalid();
            long val = ReadPointerSizedInt(handle);
            if (val == 0)
                return TypeMetadataKind.None;
            if (val > kMaxDiscriminator)
                return TypeMetadataKind.Class;
            return (TypeMetadataKind)val;
        }
    }

    /// <summary>
    /// Whether this type satisfies a Swift class requirement (<c>T: AnyObject</c>): a Swift,
    /// Objective-C or foreign class, or an existential bound to classes with no witness tables
    /// (<c>AnyObject</c>, an <c>@objc</c> protocol). It is the Swift runtime's own test, which
    /// does not count a foreign reference type as a class.
    /// </summary>
    public bool SatisfiesClassConstraint
    {
        get
        {
            switch (Kind)
            {
                case TypeMetadataKind.Class:
                case TypeMetadataKind.ObjCClassWrapper:
                case TypeMetadataKind.ForeignClass:
                    return true;
                case TypeMetadataKind.Existential:
                    // The flags word follows the kind: its low 24 bits count the witness tables, and
                    // its top bit is set when the existential is NOT bound to classes.
                    uint flags = unchecked((uint)Marshal.ReadInt32(handle, IntPtr.Size));
                    return (flags & 0x80000000u) == 0 && (flags & 0x00FFFFFFu) == 0;
                default:
                    return false;
            }
        }
    }

    /// <summary>
    /// Throws when <paramref name="metadata"/>, a C# type argument's metadata, does not satisfy the
    /// class requirement a Swift member places on it. Called before the member reaches Swift, where
    /// a type argument that does not satisfy it ends the process.
    /// </summary>
    /// <param name="metadata">The type argument's Swift metadata.</param>
    /// <param name="typeArgument">The C# type argument.</param>
    /// <param name="typeParameterName">The generic parameter the requirement is on.</param>
    /// <exception cref="ArgumentException">The type argument is not a class type to Swift.</exception>
    public static void ThrowIfNotClassConstrained(TypeMetadata metadata, Type typeArgument, string typeParameterName)
    {
        if (!metadata.SatisfiesClassConstraint)
        {
            throw new ArgumentException(
                $"This member requires its type argument {typeParameterName} to be a class type (Swift '{typeParameterName}: AnyObject'); '{typeArgument}' is not.",
                typeParameterName);
        }
    }

    /// <summary>
    /// Returns a pointer to the value witness table for the given type
    /// </summary>
    public unsafe ValueWitnessTable* ValueWitnessTable
    {
        get
        {
            // Routes through the same null-handle guard as Kind so a null (typically OS-gated,
            // weak-linked) metadata accessor surfaces one consistent, catchable
            // PlatformNotSupportedException instead of a native segfault from dereferencing null.
            ThrowOnInvalid();
            return (ValueWitnessTable*)(*((IntPtr*)handle - 1));
        }
    }

    /// <summary>
    /// Returns the size of the Swift type in bytes
    /// </summary>
    public unsafe nuint Size => this.ValueWitnessTable->Size;

    /// <summary>
    /// Returns the stride of the Swift type in bytes
    /// </summary>
    public unsafe nuint Stride => this.ValueWitnessTable->Stride;

    /// <summary>
    /// Returns the alignment of the Swift type
    /// </summary>
    public unsafe int Alignment => this.ValueWitnessTable->Alignment;

    /// <summary>
    /// Reads a pointer sized integer from the location supplied
    /// </summary>
    /// <param name="p">a pointer to memory</param>
    /// <returns></returns>
    unsafe static nint ReadPointerSizedInt(IntPtr p)
    {
        // Check for debug only. This calling code should always do the null
        // checking.
#if DEBUG
        if (p == IntPtr.Zero)
            throw new ArgumentOutOfRangeException(nameof(p));
#endif
        return *((nint*)p);
    }

    /// <summary>
    /// Returns true if other is the same as this
    /// </summary>
    /// <param name="other">a TypeMetadata object to compare</param>
    /// <returns>true if the other is the same, false otherwise</returns>
    public bool Equals(TypeMetadata other)
    {
        return other.handle == handle;
    }

    /// <summary>
    /// Returns true if and only if o is a TypeMetadata object and is equal to this
    /// </summary>
    /// <param name="o">an object to compare</param>
    /// <returns>true if the other is the same, false otherwise</returns>
    public override bool Equals(object? o)
    {
        if (o is TypeMetadata tm)
            return tm.handle == this.handle;
        return false;
    }

    /// <summary>
    /// Returns a hashcode for this TypeMetadata object
    /// </summary>
    /// <returns>A hashcode for this TypeMetadata object</returns>
    public override int GetHashCode()
    {
        return handle.GetHashCode();
    }

    static readonly TypeMetadataCache cache;
    /// <summary>
    /// Gets the type metadata cache for the runtime.
    /// </summary>
    public static ITypeMetadataCache Cache => cache;

    /// <summary>
    /// Attempt to get the Swift type metadata for the given object instance
    /// </summary>
    /// <typeparam name="T">The type of the object</typeparam>
    /// <param name="result">The result of looked up type metadata</param>
    /// <returns>true on success false otherwise</returns>
    public static bool TryGetTypeMetadata<T>([NotNullWhen(true)] out TypeMetadata? result)
        => TryGetTypeMetadata<T>(out result, out _);

    /// <summary>
    /// The <see cref="TryGetTypeMetadata{T}(out TypeMetadata?)"/> body, additionally reporting WHY a
    /// resolution failed so <see cref="GetTypeMetadataOrThrow{T}"/> can attach the cause. Resolving a
    /// generic type's metadata resolves each type ARGUMENT's metadata first, so the failure that
    /// matters is usually about a type other than <typeparamref name="T"/>.
    /// </summary>
    [UnconditionalSuppressMessage("Trimming", "IL2087",
        Justification = "typeof(T) satisfies DynamicallyAccessedMembers at runtime; types preserved for consumers by the shipped ILLink.Descriptors.xml — the per-binding descriptor delivered in buildTransitive/ for generator-emitted open generics, or Swift.Runtime's own embedded+rooted descriptor for Runtime-owned ISwiftObject types (NOT the BindingTests app's TrimmerRoots.xml, which consumers never receive)")]
    internal static bool TryGetTypeMetadata<T>([NotNullWhen(true)] out TypeMetadata? result, out Exception? resolutionFailure)
        => TryGetTypeMetadata(typeof(T), out result, out resolutionFailure);

    /// <summary>
    /// The by-Type sibling of <see cref="TryGetTypeMetadata{T}(out TypeMetadata?, out Exception?)"/>, for callers
    /// that only know the type as a <see cref="Type"/> — tuple element lookups, and
    /// <c>SwiftMarshal</c>'s per-element tuple marshalling. Every lookup the generic form performs is
    /// already driven by <c>typeof(T)</c>, so this is the same resolution with no generic instantiation
    /// involved: closing the generic reflectively (<c>MakeGenericMethod</c>) is unsupported on NativeAOT and
    /// threw out of reverse-dispatch receivers, whose UnmanagedCallersOnly frames fail-fast the process.
    /// </summary>
    internal static bool TryGetTypeMetadata(
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicMethods | DynamicallyAccessedMemberTypes.NonPublicMethods)] Type type,
        [NotNullWhen(true)] out TypeMetadata? result,
        out Exception? resolutionFailure)
    {
        resolutionFailure = null;
        if (cache.TryGet(type, out result))
            return true;
        return TryGetTypeMetadataUncached(type, out result, out resolutionFailure);
    }

    /// <summary>
    /// Attempt to get the Swift type metadata for the given type
    /// </summary>
    /// <typeparam name="T">The type of the object</typeparam>
    /// <returns>The result of the looked up type metadata on success</returns>
    /// <exception cref="SwiftRuntimeException">Throws when lookup fails</exception>
    public static TypeMetadata GetTypeMetadataOrThrow<T>()
    {
        if (TryGetTypeMetadata<T>(out var result, out var resolutionFailure))
            return result.Value;
        throw resolutionFailure is null
            ? new SwiftRuntimeException($"Unable to get type metadata for type {typeof(T).Name}")
            : new SwiftRuntimeException($"Unable to get type metadata for type {typeof(T).Name}", resolutionFailure);
    }

    /// <summary>
    /// Registers Swift type metadata for a C# type in the metadata cache.
    /// Used by generated module initializers to register metadata for simple enum types
    /// that cannot implement ISwiftObject (C# enum limitation). Without registration,
    /// SwiftOptional&lt;T&gt; would get the wrong Optional layout (tag-byte vs extra-inhabitant).
    /// </summary>
    /// <param name="type">The C# type to register metadata for.</param>
    /// <param name="metadata">The Swift type metadata obtained via P/Invoke.</param>
    public static void RegisterMetadata(Type type, TypeMetadata metadata)
    {
        if (metadata.IsValid)
            cache.GetOrAdd(type, _ => metadata);
    }

    /// <summary>
    /// Registers Swift type metadata and the NewFromPayload factory, then returns the
    /// metadata size. Used as a `_payloadSize` initializer for generated bound-generic
    /// types so that on NativeAOT, RunClassConstructor → static field init populates both
    /// the metadata cache AND NewFromPayloadDispatcher. Registering the factory here
    /// makes MarshalFromSwift trim-safe for generic instantiations instead of relying on
    /// reflection on explicit interface implementations.
    /// </summary>
    public static nuint RegisterAndGetSize(Type type, TypeMetadata metadata, Func<IntPtr, object> newFromPayloadFactory)
    {
        RegisterMetadata(type, metadata);
        Swift.Runtime.InteropServices.NewFromPayloadDispatcher.Register(type, newFromPayloadFactory);
        return metadata.Size;
    }

    /// <summary>
    /// Attempt to get the Swift type metadata but without accessing the cache
    /// </summary>
    /// <param name="type">The type to resolve metadata for</param>
    /// <param name="result">The result of looked up type metadata</param>
    /// <param name="resolutionFailure">The exception a type's own metadata resolution threw, if any, so the caller can report the cause.</param>
    /// <returns>true on success false otherwise</returns>
    /// <exception cref="NotImplementedException">Throws if unable to look up the ISwiftObject.GetTypeMetadata method.</exception>
    [UnconditionalSuppressMessage("Trimming", "IL2059",
        Justification = "RunClassConstructor is a NativeAOT fallback in try-catch; type is always an ISwiftObject whose static constructor is preserved")]
    static bool TryGetTypeMetadataUncached(
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicMethods | DynamicallyAccessedMemberTypes.NonPublicMethods)] Type type,
        [NotNullWhen(true)] out TypeMetadata? result,
        out Exception? resolutionFailure)
    {
        resolutionFailure = null;
        if (typeof(ISwiftObject).IsAssignableFrom(type))
        {
            // Resolve cache-first through the typed metadata factory, falling back to the reflective
            // last resort only for unregistered types (Finding 32). The reflection path invokes
            // GetTypeMetadata directly on the concrete type, bypassing SwiftObjectHelper<T> generic
            // instantiation — static virtual dispatch in generic contexts crashes Mono JIT
            // (jit-info.c:918). On NativeAOT, reflection works because methods are preserved via
            // DynamicallyAccessedMembers annotations on InvokeGetTypeMetadata.
            //
            // This is a Try-pattern API, and a type's GetTypeMetadata may THROW rather than return an
            // invalid handle — a generic wrapper resolves each type argument first, and an argument
            // whose metadata is unavailable throws out of the ConcurrentDictionary factory the wrapper
            // caches through. Letting that escape turns "false" into an exception at every caller,
            // including reverse-dispatch receivers, whose UnmanagedCallersOnly frames fail-fast the
            // process instead of reporting which type could not be resolved. Catch it, report it to
            // GetTypeMetadataOrThrow as the cause, and let the remaining lookups below have their turn.
            TypeMetadata candidate = default;
            try
            {
                candidate = SwiftObjectReflectionHelper.ResolveTypeMetadataCacheFirst(type);
            }
            catch (Exception ex)
            {
                resolutionFailure = ex is TargetInvocationException { InnerException: { } inner } ? inner : ex;
            }

            // GetTypeMetadata can return an IntPtr.Zero
            if (candidate.IsValid)
            {
                result = candidate;
                return true;
            }

            // NativeAOT fallback: reflection may fail for explicit interface implementations
            // on generic type instantiations (e.g., SwiftOptional<SwiftString>). Trigger
            // type initialization, which runs static field initializers that call
            // SwiftObjectHelper<T>.GetTypeMetadata() → DirectDispatchGetTypeMetadata(),
            // populating the metadata cache, the NewFromPayload factory, and the typed metadata factory.
            if (SwiftRuntimeInfo.IsNativeAotRuntime)
            {
                try
                {
                    RuntimeHelpers.RunClassConstructor(type.TypeHandle);
                    if (cache.TryGet(type, out result))
                        return true;
                }
                catch
                {
                    // Type initialization may fail; fall through to other lookups.
                }
            }
        }

        // NB - all further methods here should finish by putting the type into the cache

        // Handle tuple types (ValueTuple<T1, T2, ...>)
        // Note: Tuple metadata lookup uses reflection internally, but this is intentional
        // for the generic runtime path. Generated bindings use inline code instead.
        if (IsValueTupleType(type))
        {
            if (TryGetTupleTypeMetadata(type, out var tupleMetadata))
            {
                cache.GetOrAdd(type, _ => tupleMetadata);
                result = tupleMetadata;
                return true;
            }
        }

        // Handle closure/delegate types
        // Closures are represented as Function metadata kind in Swift
        // For now, return a basic metadata that indicates this is a closure type
        if (typeof(Delegate).IsAssignableFrom(type))
        {
            // Swift closures have a fixed size of 2 machine words (function pointer + context)
            // We don't have actual Swift metadata for arbitrary C# delegate types,
            // but we can indicate this is a function type
            // Full implementation would require runtime construction of function metadata
            // using swift_getFunctionTypeMetadata
            result = null;
            return false;
        }

        // The class-bound single-protocol carrier: registered by a binding's module initializer
        // when one has run, otherwise built here from a standard-library protocol.
        if (type == typeof(ClassExistentialContainer1))
            return TryGetClassBoundCarrierMetadata(out result);

        // Handle existential container types (ExistentialContainer0 through ExistentialContainer8)
        // Direct CallConvSwift P/Invoke to swift_getExistentialTypeMetadata is preferred,
        // with fallback to SwiftBindingsRuntime @_cdecl wrapper.
        if (typeof(IExistentialContainer).IsAssignableFrom(type))
        {
            var numProtocols = GetProtocolCountFromExistentialType(type);

            // Try direct CallConvSwift P/Invoke first, then fall back to @_cdecl wrapper
            if (TryGetExistentialTypeMetadataViaWrapper(numProtocols, out var existentialMetadata))
            {
                cache.GetOrAdd(type, _ => existentialMetadata);
                result = existentialMetadata;
                return true;
            }

            // Wrapper unavailable or returned zero.
            throw new SwiftRuntimeException(
                $"Failed to get existential metadata for {type.Name} ({numProtocols} protocol(s)). " +
                "Ensure the SwiftBindings.Runtime package is referenced so its native SwiftBindingsRuntime.framework is embedded in your app bundle.");
        }

        // Handle CoreGraphics struct types (CGPoint, CGRect, CGSize).
        // These are Clang-imported types whose metadata descriptors are local symbols
        // (not exported from any system library). SwiftBindingsRuntime provides @_cdecl
        // wrappers that return the metadata via P/Invoke.
        if (type == typeof(CGPoint) || type == typeof(CGRect) || type == typeof(CGSize))
        {
            if (TryGetCoreGraphicsMetadata(type, out var cgMetadata))
            {
                cache.GetOrAdd(type, _ => cgMetadata.Value);
                result = cgMetadata;
                return true;
            }
        }

        // Handle Foundation value types mapped to .NET types in FoundationDatabase.xml.
        // System.Guid ↔ Foundation.UUID is the primary case: SwiftOptional<Guid> needs
        // UUID metadata for correct Optional layout. Foundation.Date maps to double
        // (already covered by KnownMetadata), but we register Date metadata too for
        // correctness when the caller explicitly needs Foundation.Date's metadata
        // rather than Swift.Double's.
        if (type == typeof(Guid))
        {
            if (TryGetFoundationMetadata(type, out var foundationMetadata))
            {
                cache.GetOrAdd(type, _ => foundationMetadata.Value);
                result = foundationMetadata;
                return true;
            }
        }

        // Handle System.Numerics SIMD struct types (Vector2, Vector3, Vector4, Quaternion).
        // These are blittable C# structs that map to Swift simd_float2/3/4 and simd_quatf
        // (from the simd module) — the canonical projection for Swift.SIMD2/3/4<Float> and
        // Swift.simd_quatf via BoundGenericSimdAliases. Like CoreGraphics types, the
        // underlying simd_floatN are Clang-imported into Swift, so their metadata
        // descriptors are local symbols only reachable through @_cdecl wrappers in
        // SwiftBindingsRuntime. Generic types instantiated with these (e.g. RealityKit's
        // MeshBuffer<Vector3>, UnsafeForceEffectBuffer<Quaternion>) need this branch so
        // the metadata accessor for the outer generic can resolve TypeMetadata for the
        // SIMD-typed argument at runtime.
        if (type == typeof(Vector2) || type == typeof(Vector3) ||
            type == typeof(Vector4) || type == typeof(Quaternion) ||
            type == typeof(Matrix4x4))
        {
            if (TryGetNumericsMetadata(type, out var numericsMetadata))
            {
                cache.GetOrAdd(type, _ => numericsMetadata.Value);
                result = numericsMetadata;
                return true;
            }
        }

        // SwiftVoid stands in for Swift's () empty tuple in generic contexts
        // (e.g., SwiftResult<SwiftVoid, E> for Result<(), E>). Resolve it to the
        // empty-tuple metadata via swift_getTupleTypeMetadata(0 elements).
        if (type == typeof(SwiftVoid))
        {
            unsafe
            {
                var emptyTupleMetadata = swift_getTupleTypeMetadata(
                    TypeMetadataRequest.Complete, 0, null, IntPtr.Zero, IntPtr.Zero);
                if (emptyTupleMetadata.IsValid)
                {
                    cache.GetOrAdd(type, _ => emptyTupleMetadata);
                    result = emptyTupleMetadata;
                    return true;
                }
            }
        }

        // Registered metadata: a simple C# enum's, which the generated module initializer registers
        // through the binding's @_cdecl metadata wrapper (RegisterMetadata), and a carrier a binding
        // registers for its own types (SwiftObjectKey<TIdentity>). There is no fallback to an enum's
        // underlying integer metadata: that gives the wrong Optional<T> layout (a tag byte where Swift
        // uses extra inhabitants). Nothing calls into a module for its enum's sake, so the initializer
        // may not have run yet; run it and look again.
        try
        {
            OwningModuleInitializers.Run(type);
        }
        catch (Exception ex)
        {
            resolutionFailure = ex;
            result = null;
            return false;
        }
        return cache.TryGet(type, out result);
    }

    /// <summary>
    /// Attempts to get type metadata for CoreGraphics struct types via SwiftBindingsRuntime.
    /// </summary>
    static bool TryGetCoreGraphicsMetadata(Type type, [NotNullWhen(true)] out TypeMetadata? result)
    {
        try
        {
            IntPtr metadataPtr;
            if (type == typeof(CGPoint))
                metadataPtr = CoreGraphicsNativeMethods.CGPoint_GetMetadata();
            else if (type == typeof(CGRect))
                metadataPtr = CoreGraphicsNativeMethods.CGRect_GetMetadata();
            else if (type == typeof(CGSize))
                metadataPtr = CoreGraphicsNativeMethods.CGSize_GetMetadata();
            else
            {
                result = null;
                return false;
            }

            if (metadataPtr != IntPtr.Zero)
            {
                result = FromHandle(metadataPtr);
                return true;
            }
        }
        catch (DllNotFoundException) { }
        catch (EntryPointNotFoundException) { }

        result = null;
        return false;
    }

    /// <summary>
    /// P/Invoke declarations for CoreGraphics type metadata accessors
    /// in SwiftBindingsRuntime.
    /// </summary>
    static class CoreGraphicsNativeMethods
    {
        private const string LibraryName = "SwiftBindingsRuntime";

        [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl,
                   EntryPoint = "SBW_CGPoint_GetMetadata")]
        public static extern IntPtr CGPoint_GetMetadata();

        [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl,
                   EntryPoint = "SBW_CGRect_GetMetadata")]
        public static extern IntPtr CGRect_GetMetadata();

        [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl,
                   EntryPoint = "SBW_CGSize_GetMetadata")]
        public static extern IntPtr CGSize_GetMetadata();
    }

    /// <summary>
    /// Attempts to get type metadata for Foundation value types via SwiftBindingsRuntime.
    /// Covers foreign value-type mappings in FoundationDatabase.xml that have no
    /// ISwiftObject implementation (e.g. System.Guid ↔ Foundation.UUID).
    /// </summary>
    static bool TryGetFoundationMetadata(Type type, [NotNullWhen(true)] out TypeMetadata? result)
    {
        try
        {
            IntPtr metadataPtr;
            if (type == typeof(Guid))
                metadataPtr = FoundationNativeMethods.UUID_GetMetadata();
            else
            {
                result = null;
                return false;
            }

            if (metadataPtr != IntPtr.Zero)
            {
                result = FromHandle(metadataPtr);
                return true;
            }
        }
        catch (DllNotFoundException) { }
        catch (EntryPointNotFoundException) { }

        result = null;
        return false;
    }

    /// <summary>
    /// P/Invoke declarations for Foundation value-type metadata accessors
    /// in SwiftBindingsRuntime.
    /// </summary>
    static class FoundationNativeMethods
    {
        private const string LibraryName = "SwiftBindingsRuntime";

        [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl,
                   EntryPoint = "SBW_UUID_GetMetadata")]
        public static extern IntPtr UUID_GetMetadata();

        [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl,
                   EntryPoint = "SBW_Date_GetMetadata")]
        public static extern IntPtr Date_GetMetadata();

        [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl,
                   EntryPoint = "SBW_Decimal_GetMetadata")]
        public static extern IntPtr Decimal_GetMetadata();
    }

    /// <summary>
    /// Attempts to get type metadata for System.Numerics SIMD struct types via SwiftBindingsRuntime.
    /// Maps Vector2/3/4 and Quaternion to their Swift simd_float2/3/4 and simd_quatf
    /// counterparts. The Swift types are Clang-imported, so their metadata descriptors are
    /// local symbols accessible only through @_cdecl wrappers.
    /// </summary>
    static bool TryGetNumericsMetadata(Type type, [NotNullWhen(true)] out TypeMetadata? result)
    {
        try
        {
            IntPtr metadataPtr;
            if (type == typeof(Vector2))
                metadataPtr = NumericsNativeMethods.SimdFloat2_GetMetadata();
            else if (type == typeof(Vector3))
                metadataPtr = NumericsNativeMethods.SimdFloat3_GetMetadata();
            else if (type == typeof(Vector4))
                metadataPtr = NumericsNativeMethods.SimdFloat4_GetMetadata();
            else if (type == typeof(Quaternion))
                metadataPtr = NumericsNativeMethods.SimdQuatf_GetMetadata();
            else if (type == typeof(Matrix4x4))
                metadataPtr = NumericsNativeMethods.SimdFloat4x4_GetMetadata();
            else
            {
                result = null;
                return false;
            }

            if (metadataPtr != IntPtr.Zero)
            {
                result = FromHandle(metadataPtr);
                return true;
            }
        }
        catch (DllNotFoundException) { }
        catch (EntryPointNotFoundException) { }

        result = null;
        return false;
    }

    /// <summary>
    /// P/Invoke declarations for System.Numerics SIMD type metadata accessors
    /// in SwiftBindingsRuntime. Each maps to a Clang-imported Swift simd type:
    /// Vector2 ↔ simd_float2, Vector3 ↔ simd_float3, Vector4 ↔ simd_float4,
    /// Quaternion ↔ simd_quatf, Matrix4x4 ↔ simd_float4x4. Layout is bit-compatible
    /// (16-byte stride for Vector3 matches Swift's simd_float3 4-element padding).
    /// </summary>
    static class NumericsNativeMethods
    {
        private const string LibraryName = "SwiftBindingsRuntime";

        [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl,
                   EntryPoint = "SBW_simd_float2_GetMetadata")]
        public static extern IntPtr SimdFloat2_GetMetadata();

        [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl,
                   EntryPoint = "SBW_simd_float3_GetMetadata")]
        public static extern IntPtr SimdFloat3_GetMetadata();

        [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl,
                   EntryPoint = "SBW_simd_float4_GetMetadata")]
        public static extern IntPtr SimdFloat4_GetMetadata();

        [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl,
                   EntryPoint = "SBW_simd_quatf_GetMetadata")]
        public static extern IntPtr SimdQuatf_GetMetadata();

        [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl,
                   EntryPoint = "SBW_simd_float4x4_GetMetadata")]
        public static extern IntPtr SimdFloat4x4_GetMetadata();
    }

    /// <summary>
    /// Gets the protocol count from an existential container type name.
    /// </summary>
    /// <param name="type">The existential container type.</param>
    /// <returns>The number of protocols (0-8).</returns>
    [UnconditionalSuppressMessage("Trimming", "IL2067",
        Justification = "IExistentialContainer types are value types with default constructors")]
    private static int GetProtocolCountFromExistentialType(Type type)
    {
        // ExistentialContainer0 -> 0, ExistentialContainer1 -> 1, etc.
        var name = type.Name;
        const string prefix = "ExistentialContainer";
        if (name.StartsWith(prefix) &&
            int.TryParse(name.AsSpan(prefix.Length), out var count))
            return count;

        // Wrapper types (AnyError, etc.): read Count from default instance
        if (type.IsValueType && typeof(IExistentialContainer).IsAssignableFrom(type))
        {
            var instance = (IExistentialContainer)Activator.CreateInstance(type)!;
            return instance.Count;
        }

        return 0;
    }

    /// <summary>
    /// Gets the type metadata for an existential type with the given number of protocol constraints.
    /// </summary>
    /// <param name="numProtocols">The number of protocols (0 for 'Any').</param>
    /// <returns>The existential type metadata.</returns>
    public static TypeMetadata GetExistentialTypeMetadata(int numProtocols)
    {
        if (TryGetExistentialTypeMetadataViaWrapper(numProtocols, out var result))
            return result;

        throw new SwiftRuntimeException(
            $"Failed to get existential metadata for {numProtocols} protocol(s). " +
            "Ensure the SwiftBindings.Runtime package is referenced so its native SwiftBindingsRuntime.framework is embedded in your app bundle.");
    }

    /// <summary>
    /// The <c>any P</c> metadata of one protocol that is not class-bound, built from its descriptor:
    /// the opaque layout, three inline words, the dynamic type and one witness table.
    /// </summary>
    /// <param name="protocol">The protocol's descriptor.</param>
    /// <exception cref="SwiftRuntimeException">The runtime returned no metadata.</exception>
    internal static unsafe TypeMetadata GetOpaqueExistentialTypeMetadata(ProtocolDescriptor protocol)
    {
        IntPtr descriptor = protocol.Handle;
        // classConstraint 1 is ProtocolClassConstraint::Any, the opaque layout; 0 (::Class) would
        // describe the two-word class-bound existential. The protocol array is read synchronously.
        var handle = SwiftCoreNativeMethods.GetExistentialTypeMetadata(1, IntPtr.Zero, 1, (IntPtr)(&descriptor));
        if (handle == IntPtr.Zero)
            throw new SwiftRuntimeException("swift_getExistentialTypeMetadata returned no metadata for a single opaque protocol.");
        return new TypeMetadata(handle);
    }

    /// <summary>
    /// Direct CallConvSwift P/Invoke to the Swift runtime's existential metadata function.
    /// Proven safe on both Mono and NativeAOT (NativeAOT investigation, March 2026).
    /// </summary>
    private static class SwiftCoreNativeMethods
    {
        // First parameter is ProtocolClassConstraint (Class = 0, Any = 1), NOT a metadata
        // request — it selects the existential layout: Any = opaque inline-buffer (3 words +
        // metadata, plus one word per witness table); Class = single class reference + witness
        // tables. Passing the wrong constraint returns a correctly-typed but wrongly-sized
        // metadata.
        [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvSwift)])]
        [DllImport(KnownLibraries.SwiftCore, EntryPoint = "swift_getExistentialTypeMetadata")]
        public static extern IntPtr GetExistentialTypeMetadata(
            nint classConstraint, IntPtr superclass, nint numProtocols, IntPtr protocols);
    }

    /// <summary>
    /// P/Invoke declarations for the SwiftBindingsRuntime library (legacy fallback).
    /// </summary>
    private static class RuntimeNativeMethods
    {
        private const string LibraryName = "SwiftBindingsRuntime";

        [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl,
                   EntryPoint = "SwiftBindings_GetExistentialTypeMetadata")]
        public static extern IntPtr GetExistentialTypeMetadata(nint numProtocols);
    }

    /// <summary>
    /// Gets existential type metadata. For N=0, prefers the direct CallConvSwift P/Invoke.
    /// For N > 0, uses the SwiftBindingsRuntime @_cdecl wrapper which constructs metadata
    /// via Swift's type system (avoiding the complex ProtocolDescriptorRef format).
    /// </summary>
    private static bool TryGetExistentialTypeMetadataViaWrapper(int numProtocols, out TypeMetadata result)
    {
        result = Zero;

        // For N=0, try the direct CallConvSwift P/Invoke first (no protocol descriptors needed).
        if (numProtocols == 0)
        {
            try
            {
                // classConstraint = 1 (ProtocolClassConstraint::Any) — the opaque inline-buffer
                // existential. For numProtocols = 0 this is 'Any' (4-word, 32-byte stride). Passing
                // 0 (::Class) would instead return 'AnyObject' (1-word, 8-byte stride) and under-size
                // every boxed 'Any' value slot (e.g. SwiftDictionary<_, ExistentialContainer0> values).
                var handle = SwiftCoreNativeMethods.GetExistentialTypeMetadata(
                    1, IntPtr.Zero, 0, IntPtr.Zero);
                if (handle != IntPtr.Zero)
                {
                    result = new TypeMetadata(handle);
                    return true;
                }
            }
            catch (DllNotFoundException) { }
            catch (EntryPointNotFoundException) { }
        }

        // For all N (including N > 0), use the @_cdecl wrapper in SwiftBindingsRuntime.
        // The Swift wrapper uses marker protocols to construct existential metadata
        // with the correct number of witness table slots via Swift's type system.
        try
        {
            var handle = RuntimeNativeMethods.GetExistentialTypeMetadata((nint)numProtocols);
            if (handle != IntPtr.Zero)
            {
                result = new TypeMetadata(handle);
                return true;
            }
        }
        catch (DllNotFoundException) { }
        catch (EntryPointNotFoundException) { }

        return false;
    }

    /// <summary>
    /// Builds and registers the class-existential value-witness metadata for the class-bound
    /// single-protocol existential carrier <see cref="ClassExistentialContainer1"/> from a binding's
    /// own class-bound protocol. Called once per class-bound protocol from generated module
    /// initializers; idempotent (first registration wins). The class-existential VWT (retain word0,
    /// copy the witness word opaquely) and 16-byte stride are protocol-agnostic for a given arity, so
    /// any class-bound arity-1 descriptor yields copy-correct metadata — the real witness table travels
    /// in the element data and is preserved by the protocol-agnostic copy. Mirrors the shipped
    /// <c>SwiftResult</c> AnyError path (real protocol descriptor → <c>swift_getExistentialTypeMetadata</c>).
    /// </summary>
    /// <remarks>
    /// The registration is a preference, not a prerequisite: a lookup that finds nothing registered
    /// builds the same layout from a standard-library protocol (see
    /// <see cref="TryGetClassBoundCarrierMetadata"/>), so a member of one module returning another
    /// module's class-bound <c>[any P]</c> does not depend on the protocol owner's initializer having run.
    /// </remarks>
    /// <param name="libraryName">Library exporting the protocol descriptor symbol.</param>
    /// <param name="protocolDescriptorSymbol">The mangled <c>$s…Mp</c> protocol descriptor symbol.</param>
    public static void RegisterClassBoundExistentialMetadata(string libraryName, string protocolDescriptorSymbol)
    {
        // The carrier metadata is shared and protocol-agnostic for the arity; first registration wins.
        if (cache.TryGet(typeof(ClassExistentialContainer1), out _))
            return;
        if (TryBuildClassBoundExistentialMetadata(libraryName, protocolDescriptorSymbol, out var metadata))
            RegisterMetadata(typeof(ClassExistentialContainer1), metadata);
    }

    /// <summary>
    /// A protocol every process can name, used to build the <see cref="ClassExistentialContainer1"/>
    /// layout when no binding has registered one of its own: <c>Swift.CustomStringConvertible</c>,
    /// whose descriptor libswiftCore exports. It is a plain Swift protocol (not @objc, not
    /// <c>Error</c>), so with the class constraint it lowers to the same two-word class existential
    /// as any class-bound <c>any P</c>.
    /// </summary>
    private const string ClassBoundCarrierFallbackProtocolSymbol = "$ss23CustomStringConvertibleMp";

    /// <summary>
    /// Resolves the <see cref="ClassExistentialContainer1"/> carrier on a cache miss. The carrier's
    /// metadata is protocol-agnostic for its arity, so it does not need the protocol a particular
    /// array element conforms to; it only needs a class-constrained existential with one witness
    /// table. A binding's module initializer may already have registered one from its own protocol
    /// (that registration is kept and wins), but nothing guarantees it ran: a member of module A
    /// returning <c>[any B.P]</c> for a class-bound <c>P</c> declared in B sizes the array before
    /// anything has touched B, and A may declare no class-bound protocol of its own.
    /// </summary>
    private static bool TryGetClassBoundCarrierMetadata([NotNullWhen(true)] out TypeMetadata? result)
    {
        if (TryBuildClassBoundExistentialMetadata(KnownLibraries.SwiftCore, ClassBoundCarrierFallbackProtocolSymbol, out var metadata))
        {
            // A module initializer that registered concurrently keeps its entry.
            result = cache.GetOrAdd(typeof(ClassExistentialContainer1), _ => metadata);
            return true;
        }
        result = null;
        return false;
    }

    /// <summary>
    /// Builds the class-constrained single-protocol existential metadata over the protocol whose
    /// descriptor <paramref name="libraryName"/> exports as <paramref name="protocolDescriptorSymbol"/>.
    /// </summary>
    private static bool TryBuildClassBoundExistentialMetadata(string libraryName, string protocolDescriptorSymbol, out TypeMetadata metadata)
    {
        metadata = Zero;
        try
        {
            var descriptor = ProtocolDescriptor.LoadFromSymbol(libraryName, protocolDescriptorSymbol);
            if (!descriptor.IsValid)
                return false;
            IntPtr descHandle = Unsafe.As<ProtocolDescriptor, IntPtr>(ref descriptor);
            unsafe
            {
                // classConstraint = 0 (ProtocolClassConstraint::Class — selects the 16-byte
                // class-existential value witnesses that retain word0); superclass = null (layout
                // and VWT are driven by the class constraint + witness-table count, not the
                // superclass); numProtocols = 1; protocols = &descriptor.
                var handle = SwiftCoreNativeMethods.GetExistentialTypeMetadata(
                    0, IntPtr.Zero, 1, (IntPtr)(&descHandle));
                if (handle == IntPtr.Zero)
                    return false;
                metadata = new TypeMetadata(handle);
                return true;
            }
        }
        catch (DllNotFoundException) { }
        catch (EntryPointNotFoundException) { }
        // LoadFromSymbol reports a library or symbol it cannot resolve this way.
        catch (SwiftRuntimeException) { }
        return false;
    }

    /// <summary>
    /// Determines whether the specified type is a ValueTuple type.
    /// </summary>
    /// <param name="type">The type to check.</param>
    /// <returns><c>true</c> if the type is a ValueTuple; otherwise, <c>false</c>.</returns>
    public static bool IsValueTupleType(Type type)
    {
        if (!type.IsGenericType)
            return false;

        var genericDef = type.GetGenericTypeDefinition();
        return genericDef == typeof(ValueTuple<>) ||
               genericDef == typeof(ValueTuple<,>) ||
               genericDef == typeof(ValueTuple<,,>) ||
               genericDef == typeof(ValueTuple<,,,>) ||
               genericDef == typeof(ValueTuple<,,,,>) ||
               genericDef == typeof(ValueTuple<,,,,,>) ||
               genericDef == typeof(ValueTuple<,,,,,,>);
    }

    /// <summary>
    /// Gets the element types from a ValueTuple type.
    /// </summary>
    /// <param name="tupleType">The ValueTuple type.</param>
    /// <returns>An array of element types.</returns>
    public static Type[] GetTupleElementTypes(Type tupleType)
    {
        if (!IsValueTupleType(tupleType))
            throw new ArgumentException("Type is not a ValueTuple", nameof(tupleType));

        return tupleType.GetGenericArguments();
    }

    /// <summary>
    /// Attempts to get tuple type metadata for a C# ValueTuple type.
    /// </summary>
    /// <param name="tupleType">The ValueTuple type.</param>
    /// <param name="result">The resulting tuple metadata.</param>
    /// <returns><c>true</c> if metadata was successfully retrieved; otherwise, <c>false</c>.</returns>
    [UnconditionalSuppressMessage("Trimming", "IL2062",
        Justification = "Element types come from a ValueTuple's own generic arguments, so each is a type the tuple's own metadata already keeps; types preserved for consumers by the shipped ILLink.Descriptors.xml — the per-binding descriptor delivered in buildTransitive/ for generator-emitted open generics, or Swift.Runtime's own embedded+rooted descriptor for Runtime-owned ISwiftObject types (NOT the BindingTests app's TrimmerRoots.xml, which consumers never receive)")]
    private static unsafe bool TryGetTupleTypeMetadata(Type tupleType, out TypeMetadata result)
    {
        result = Zero;

        var elementTypes = GetTupleElementTypes(tupleType);
        var elementCount = elementTypes.Length;

        if (elementCount == 0 || elementCount > 7)
            return false;

        // Get metadata for each element type. Resolved BY TYPE rather than by closing
        // TryGetTypeMetadata<T> reflectively: MakeGenericMethod is unsupported on NativeAOT and threw
        // NotSupportedException out of every tuple lookup there, which fail-fasts the process when the
        // lookup sits under an UnmanagedCallersOnly reverse-dispatch frame.
        var elementMetadata = new TypeMetadata[elementCount];
        for (int i = 0; i < elementCount; i++)
        {
            if (!TryGetTypeMetadata(elementTypes[i], out var metadata, out _))
                return false;

            elementMetadata[i] = metadata.Value;
        }

        // Allocate array of element metadata pointers
        var elementsArray = stackalloc IntPtr[elementCount];
        for (int i = 0; i < elementCount; i++)
        {
            elementsArray[i] = elementMetadata[i].Handle;
        }

        // Call Swift runtime to get tuple metadata
        // flags is just the number of elements for basic tuples
        result = swift_getTupleTypeMetadata(
            TypeMetadataRequest.Complete,
            (nuint)elementCount,
            elementsArray,
            IntPtr.Zero, // no labels
            IntPtr.Zero  // let Swift compute the value witness table
        );

        return result.IsValid;
    }

    /// <summary>
    /// Gets the type metadata for a Swift tuple type.
    /// </summary>
    /// <param name="request">The metadata request type.</param>
    /// <param name="flags">Flags encoding the number of elements.</param>
    /// <param name="elements">Pointer to array of element metadata.</param>
    /// <param name="labels">Optional space-separated element labels (can be null).</param>
    /// <param name="proposedWitnesses">Optional proposed value witness table (can be null).</param>
    /// <returns>The tuple type metadata.</returns>
    [DllImport(KnownLibraries.SwiftCore, CallingConvention = CallingConvention.Cdecl)]
    private static extern unsafe TypeMetadata swift_getTupleTypeMetadata(
        TypeMetadataRequest request,
        nuint flags,
        IntPtr* elements,
        IntPtr labels,
        IntPtr proposedWitnesses);

    /// <summary>
    /// Gets tuple metadata for a ValueTuple type, throwing on failure.
    /// </summary>
    /// <typeparam name="T">A ValueTuple type.</typeparam>
    /// <returns>The tuple type metadata.</returns>
    /// <exception cref="SwiftRuntimeException">Thrown if tuple metadata cannot be retrieved.</exception>
    public static TypeMetadata GetTupleTypeMetadataOrThrow<T>()
    {
        if (!IsValueTupleType(typeof(T)))
            throw new ArgumentException($"Type {typeof(T).Name} is not a ValueTuple type");

        // Takes the resolution-failure overload so the reason the lookup failed — an element type with
        // no registered metadata, a missing descriptor symbol — travels out as the inner exception
        // instead of being replaced by a message that only names the tuple, the same way
        // GetTypeMetadataOrThrow surfaces it.
        if (TryGetTypeMetadata<T>(out var result, out var resolutionFailure))
            return result.Value;

        throw resolutionFailure is null
            ? new SwiftRuntimeException($"Unable to get tuple type metadata for {typeof(T).Name}")
            : new SwiftRuntimeException($"Unable to get tuple type metadata for {typeof(T).Name}", resolutionFailure);
    }

    /// <summary>
    /// Returns an enumeration of known Type and TypeMetadata objects
    /// </summary>
    /// <returns>An enumeration of known Type and TypeMetadata objects</returns>
    /// <exception cref="SwiftRuntimeException">Throws if unable to load a library containing known types</exception>
    static IEnumerable<(Type, TypeMetadata)> KnownMetadata()
    {
        var libraryHandle = NativeLibrary.Load(KnownLibraries.SwiftCore);
        if (libraryHandle == IntPtr.Zero)
            throw new SwiftRuntimeException($"Unable to load library {KnownLibraries.SwiftCore}");
        // types from libSwiftCore
        yield return (typeof(bool), MetadataFromNativeLibrary(libraryHandle, "$sSbN"));
        yield return (typeof(nint), MetadataFromNativeLibrary(libraryHandle, "$sSiN"));
        yield return (typeof(nuint), MetadataFromNativeLibrary(libraryHandle, "$sSuN"));
        yield return (typeof(float), MetadataFromNativeLibrary(libraryHandle, "$sSfN"));
        yield return (typeof(double), MetadataFromNativeLibrary(libraryHandle, "$sSdN"));
        yield return (typeof(sbyte), MetadataFromNativeLibrary(libraryHandle, "$ss4Int8VN"));
        yield return (typeof(byte), MetadataFromNativeLibrary(libraryHandle, "$ss5UInt8VN"));
        yield return (typeof(short), MetadataFromNativeLibrary(libraryHandle, "$ss5Int16VN"));
        yield return (typeof(ushort), MetadataFromNativeLibrary(libraryHandle, "$ss6UInt16VN"));
        yield return (typeof(int), MetadataFromNativeLibrary(libraryHandle, "$ss5Int32VN"));
        yield return (typeof(uint), MetadataFromNativeLibrary(libraryHandle, "$ss6UInt32VN"));
        yield return (typeof(long), MetadataFromNativeLibrary(libraryHandle, "$ss5Int64VN"));
        yield return (typeof(ulong), MetadataFromNativeLibrary(libraryHandle, "$ss6UInt64VN"));
        yield return (typeof(void), MetadataFromNativeLibrary(libraryHandle, "$sytN"));

        // SwiftString metadata — $sSSN is Swift.String's metadata pointer in libswiftCore.
        // Pre-populating avoids the runtime fallback path in SwiftString.GetTypeMetadata().
        yield return (typeof(Swift.SwiftString), MetadataFromNativeLibrary(libraryHandle, "$sSSN"));

        // System.String denotes Swift.String too. Every entry above is the same kind of mapping —
        // a C# type that PROJECTS a Swift type resolves to that Swift type's metadata (nint is
        // Swift.Int, bool is Swift.Bool) — and `string` is the projection of Swift.String. It has to
        // be here rather than only on the SwiftString key because a public generic surface may carry
        // the IDIOMATIC projection as its type argument: a key path emits as
        // KeyPath<Root, string>, and building its Swift metadata asks for metadata of each argument.
        // Without this the numeric arguments resolved (nint was already seeded) while a String-valued
        // one threw "Unable to get type metadata for type String" from inside the reverse-dispatch
        // receiver — an UnmanagedCallersOnly frame, so it took the process down with it.
        yield return (typeof(string), MetadataFromNativeLibrary(libraryHandle, "$sSSN"));
    }

    /// <summary>
    /// Loads type metadata from a NativeLibrary using the supplied symbol
    /// </summary>
    /// <param name="handle">handle to a library loaded by NativeLibrary</param>
    /// <param name="symbolName">Swift symbol for a type metadata object</param>
    /// <param name="libraryName">The library to load from. Defaults to libswiftCore.dylib</param>
    /// <returns>A type metadata object for the symbol</returns>
    /// <exception cref="SwiftRuntimeException">Throws on failure to load symbol</exception>
    static TypeMetadata MetadataFromNativeLibrary(IntPtr handle, string symbolName, string libraryName = KnownLibraries.SwiftCore)
    {
        if (NativeLibrary.TryGetExport(handle, symbolName, out var entryPoint))
        {
            return new TypeMetadata(entryPoint);
        }
        throw new SwiftRuntimeException($"Unable to find symbol {symbolName} in library {libraryName}");
    }


    /// <summary>
    /// Implicit conversion from TypeMetadata to void*
    /// </summary>
    public static unsafe implicit operator void*(TypeMetadata value)
    {
        return (void*)value.Handle;
    }

    /// <summary>
    /// Creates a TupleTypeMetadata accessor for this metadata.
    /// Only valid if this metadata represents a Tuple type (Kind == TypeMetadataKind.Tuple).
    /// </summary>
    /// <returns>A TupleTypeMetadata for accessing element offsets.</returns>
    /// <exception cref="InvalidOperationException">Thrown if this is not tuple metadata.</exception>
    public unsafe TupleTypeMetadata* AsTupleMetadata()
    {
        if (Kind != TypeMetadataKind.Tuple)
            throw new InvalidOperationException($"Cannot access tuple metadata for non-tuple type (kind: {Kind})");
        return (TupleTypeMetadata*)Handle;
    }

    /// <summary>
    /// Gets tuple type metadata from element types at runtime.
    /// </summary>
    /// <param name="elementMetadata">Array of element type metadata.</param>
    /// <returns>The tuple type metadata.</returns>
    public static unsafe TypeMetadata GetTupleTypeMetadataFromElements(params TypeMetadata[] elementMetadata)
    {
        if (elementMetadata == null || elementMetadata.Length == 0)
            throw new ArgumentException("At least one element metadata is required", nameof(elementMetadata));

        if (elementMetadata.Length > 7)
            throw new ArgumentException("Maximum 7 tuple elements supported", nameof(elementMetadata));

        var elementsArray = stackalloc IntPtr[elementMetadata.Length];
        for (int i = 0; i < elementMetadata.Length; i++)
        {
            elementsArray[i] = elementMetadata[i].Handle;
        }

        return swift_getTupleTypeMetadata(
            TypeMetadataRequest.Complete,
            (nuint)elementMetadata.Length,
            elementsArray,
            IntPtr.Zero,
            IntPtr.Zero
        );
    }
}

/// <summary>
/// Represents Swift's tuple type metadata layout.
/// Swift tuple metadata has a specific layout with element types and offsets
/// stored in an element vector following the base metadata.
/// </summary>
/// <remarks>
/// Swift tuple metadata layout (from Swift ABI):
/// - Offset -1: Value witness table pointer
/// - Offset 0: Kind (TypeMetadataKind.Tuple = 0x301)
/// - Offset 1: Number of elements
/// - Offset 2: Labels string pointer (space-separated, null if no labels)
/// - Offset 3+: Element vector (pairs of: element type metadata, element offset)
/// </remarks>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct TupleTypeMetadata
{
    /// <summary>
    /// The metadata kind. For tuples, this is TypeMetadataKind.Tuple (0x301).
    /// </summary>
    public nuint Kind;

    /// <summary>
    /// The number of elements in the tuple.
    /// </summary>
    public nuint NumElements;

    /// <summary>
    /// Pointer to a space-separated string of element labels.
    /// Null if no labels are present. Empty string for unlabeled elements.
    /// </summary>
    public IntPtr Labels;

    // Element vector follows immediately after this struct.
    // Each element is a pair of (TypeMetadata*, nuint offset).

    /// <summary>
    /// Gets the byte offset of a tuple element at the specified index.
    /// </summary>
    /// <param name="index">The zero-based index of the element.</param>
    /// <returns>The byte offset of the element within the tuple's memory layout.</returns>
    /// <exception cref="ArgumentOutOfRangeException">Thrown if index is out of range.</exception>
    public nuint GetElementOffset(int index)
    {
        if (index < 0 || (nuint)index >= NumElements)
            throw new ArgumentOutOfRangeException(nameof(index), $"Index {index} is out of range. Tuple has {NumElements} elements.");

        // Element vector starts immediately after this struct
        // Each element has: IntPtr typeMetadata, nuint offset
        // So the offset for element i is at: elementVector + (i * 2 + 1) * sizeof(IntPtr)
        fixed (TupleTypeMetadata* self = &this)
        {
            // Skip past the struct fields to get to element vector
            IntPtr* elementVector = (IntPtr*)((byte*)self + sizeof(TupleTypeMetadata));
            // Element i: [type at i*2, offset at i*2+1]
            return (nuint)elementVector[index * 2 + 1];
        }
    }

    /// <summary>
    /// Gets the type metadata pointer for a tuple element at the specified index.
    /// </summary>
    /// <param name="index">The zero-based index of the element.</param>
    /// <returns>The type metadata handle for the element.</returns>
    /// <exception cref="ArgumentOutOfRangeException">Thrown if index is out of range.</exception>
    public IntPtr GetElementTypeHandle(int index)
    {
        if (index < 0 || (nuint)index >= NumElements)
            throw new ArgumentOutOfRangeException(nameof(index), $"Index {index} is out of range. Tuple has {NumElements} elements.");

        fixed (TupleTypeMetadata* self = &this)
        {
            IntPtr* elementVector = (IntPtr*)((byte*)self + sizeof(TupleTypeMetadata));
            // Element i: [type at i*2, offset at i*2+1]
            return elementVector[index * 2];
        }
    }

    /// <summary>
    /// Gets the value witness table for this tuple type.
    /// </summary>
    public ValueWitnessTable* ValueWitnessTable
    {
        get
        {
            fixed (TupleTypeMetadata* self = &this)
            {
                // VWT is at offset -1 (one pointer before the metadata)
                return (ValueWitnessTable*)(*((IntPtr*)self - 1));
            }
        }
    }

    /// <summary>
    /// Gets the total size of the tuple type in bytes.
    /// </summary>
    public nuint Size => ValueWitnessTable->Size;
}
