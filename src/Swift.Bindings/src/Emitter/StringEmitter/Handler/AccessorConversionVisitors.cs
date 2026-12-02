// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

namespace BindingsGeneration;

/// <summary>
/// Shared visitor for getter conversion dispatch in property and subscript accessors.
/// Replaces duplicated switches in PropertyHandler and SubscriptHandler.
/// </summary>
internal class AccessorGetterConversionVisitor : IProjectionVisitor<(string? conversion, bool requiresDisposal)>
{
    private readonly string _resultExpr;
    private readonly bool _optionalIsDecomposed;

    /// <param name="resultExpr">The accessor call (or the local holding its result).</param>
    /// <param name="optionalIsDecomposed">
    /// True when the accessor is a decomposed Optional getter, which already returns the inner value
    /// as a C# nullable rather than a <c>SwiftOptional&lt;T&gt;</c> carrier.
    /// </param>
    public AccessorGetterConversionVisitor(string resultExpr, bool optionalIsDecomposed = false)
    {
        _resultExpr = resultExpr;
        _optionalIsDecomposed = optionalIsDecomposed;
    }

    public (string?, bool) Visit(StringProjection p) => ($"{_resultExpr}.ToString()", true);
    public (string?, bool) Visit(DataProjection p) => ($"{_resultExpr}.ToByteArray()", false);
    public (string?, bool) Visit(NativeRemappedProjection p) => ($"{_resultExpr}.{p.ToConversionMethod}()", p.RequiresDisposal);
    public (string?, bool) Visit(DateProjection p) => ($"{DateProjection.SwiftEpoch}.AddSeconds({_resultExpr})", false);
    public (string?, bool) Visit(OptionalProjection p) => OptionalAccessorGetterConversion(p, _resultExpr, _optionalIsDecomposed);
    public (string?, bool) Visit(ArrayProjection p) => ArrayGetterConversion(p, _resultExpr);
    public (string?, bool) Visit(DictionaryProjection p) => DictGetterConversion(p, _resultExpr);
    public (string?, bool) Visit(SetProjection p) => SetGetterConversion(p, _resultExpr);

    // Passthrough — no conversion needed
    public (string?, bool) Visit(BlittableProjection p) => (null, false);
    public (string?, bool) Visit(BoolProjection p) => (null, false);
    public (string?, bool) Visit(SimpleEnumProjection p) => (null, false);
    public (string?, bool) Visit(ClassProjection p) => (null, false);
    public (string?, bool) Visit(NonFrozenStructProjection p) => (null, false);
    public (string?, bool) Visit(FrozenWithMemoryProjection p) => (null, false);
    public (string?, bool) Visit(ExistentialProjection p) => (null, false);
    public (string?, bool) Visit(ClosureProjection p) => (null, false);
    public (string?, bool) Visit(AsyncProjection p) => (null, false);
    public (string?, bool) Visit(ObjCBridgedProjection p) => (null, false);
    public (string?, bool) Visit(ObjCBridgeableProjection p) => (null, false);
    public (string?, bool) Visit(ObjCRootedClassProjection p) => (null, false);
    public (string?, bool) Visit(TupleProjection p) => (null, false);
    public (string?, bool) Visit(ResultProjection p) => (null, false);
    public (string?, bool) Visit(KeyPathProjection p) => (null, false);

    // --- Shared getter helpers ---
    //
    // A property or subscript getter hands back an OWNED Swift collection, and every element read
    // through its projection (the SwiftArray/SwiftDictionary indexers, Keys/Values, the entry and set
    // enumerators) moves the element out of its slot at +1. These helpers therefore take the
    // owned-return element conversions — the same ones a function returning the collection uses — so
    // an existential element's proxy adopts that +1 and releases it on Dispose. The shared non-owning
    // GetReturnElementConversion is for borrowed receiver-callback reads only; projecting a getter's
    // elements through it leaked every element's Swift object on every read.

    internal static (string?, bool) ArrayGetterConversion(ArrayProjection arr, string resultExpr)
    {
        // ObjC bridge: resultExpr is IntPtr (NSArray handle) — convert to typed list
        if (arr.UsesObjCContainerBridge)
        {
            var conv = arr.GetReturnContainerConversion(resultExpr);
            return (conv, false);
        }
        var elemConv = arr.ElementProjection.GetOwnedReturnElementConversion("e");
        if (elemConv != null)
            return ($"{resultExpr}.AsProjected(e => {elemConv})", false);
        return (null, false);
    }

    private static (string?, bool) DictGetterConversion(DictionaryProjection dict, string resultExpr)
    {
        // ObjC bridge: resultExpr is IntPtr (NSDictionary handle) — convert to typed dictionary
        if (dict.UsesObjCContainerBridge)
        {
            var conv = dict.GetReturnContainerConversion(resultExpr);
            return (conv, false);
        }

        var keyConv = dict.KeyProjection.GetOwnedReturnElementConversion("k");
        var valConv = dict.ValueProjection.GetOwnedReturnElementConversion("v");
        if (keyConv == null && valConv == null)
            return (null, false);

        // Route through BuildAsProjected (the single owner of the AsProjected shape) instead of inlining
        // it here, so the invariant value-slot cast in CastValueSelectorBody is applied. A nested-container
        // value — e.g. the inner dictionary of [String: [String: Any]] — projects to a CONCRETE
        // Dictionary<...>, which the INVARIANT outer IReadOnlyDictionary value slot rejects (CS0266) unless
        // cast to its declared interface type. The receiver dict-setter path already delegates the same way.
        return ($"{resultExpr}{dict.BuildAsProjected(keyConv, valConv)}", false);
    }

    private static (string?, bool) SetGetterConversion(SetProjection set, string resultExpr)
    {
        // ObjC bridge: resultExpr is IntPtr (NSSet handle) — convert to typed HashSet
        if (set.UsesObjCContainerBridge)
        {
            var conv = set.GetReturnContainerConversion(resultExpr);
            return (conv, false);
        }
        var elemConv = set.ElementProjection.GetOwnedReturnElementConversion("e");
        if (elemConv != null)
            return (set.ReadSet(resultExpr, elemConv), !set.ReadsAsView);
        return (null, false);
    }

    internal static (string?, bool) OptionalAccessorGetterConversion(OptionalProjection opt, string resultExpr,
        bool optionalIsDecomposed = false)
    {
        return opt.InnerProjection.Accept(new OptionalAccessorGetterVisitor(resultExpr, optionalIsDecomposed));
    }

    internal static (string?, bool) OptionalContainerGetterConversion(
        ITypeProjection innerContainer, string resultExpr)
    {
        // ObjC bridge containers use nullable pointer ABI — resultExpr is IntPtr (0 for nil).
        if (innerContainer.UsesObjCContainerBridge)
        {
            var idiomaticType = innerContainer.PublicType;
            var conv = innerContainer.GetReturnContainerConversion(resultExpr);
            return ($"({resultExpr} == IntPtr.Zero ? ({idiomaticType}?)null : {conv})", false);
        }

        var innerHasConversion = innerContainer switch
        {
            ArrayProjection arr => arr.ElementProjection.GetReturnElementConversion("e") != null,
            DictionaryProjection dict => dict.KeyProjection.GetReturnElementConversion("k") != null
                || dict.ValueProjection.GetReturnElementConversion("v") != null,
            SetProjection set => set.ElementProjection.GetReturnElementConversion("e") != null,
            _ => false
        };
        var idiomaticTypeStd = innerContainer.PublicType;
        var someExpr = innerHasConversion
            ? innerContainer.GetReturnContainerConversion($"{resultExpr}.Some") ?? $"{resultExpr}.Some"
            : $"{resultExpr}.Some";
        return ($"({resultExpr}.Case == Swift.SwiftOptionalCases.None ? ({idiomaticTypeStd}?)null : {someExpr})", true);
    }
}

/// <summary>
/// Visitor for the inner projection of Optional in getter context.
/// Dispatches on the inner type to determine how to unwrap Optional&lt;T&gt; for the accessor return.
/// </summary>
internal class OptionalAccessorGetterVisitor : IProjectionVisitor<(string? conversion, bool requiresDisposal)>
{
    private readonly string _resultExpr;
    private readonly bool _optionalIsDecomposed;

    public OptionalAccessorGetterVisitor(string resultExpr, bool optionalIsDecomposed = false)
    {
        _resultExpr = resultExpr;
        _optionalIsDecomposed = optionalIsDecomposed;
    }

    // SwiftString is a managed CLASS, so SwiftOptional<T>'s `implicit operator T?` yields a genuine
    // null for None here and `?.` short-circuits correctly.
    public (string?, bool) Visit(StringProjection p) =>
        ($"((SwiftString?){_resultExpr})?.ToString()", true);
    // The three arms below must NOT use that same `(T?)` collapse: their inner is (or can be) a C#
    // VALUE type — Swift.Foundation.Data is a struct, a Date arrives as a double, and a frozen
    // native-remapped wrapper is a value type. `implicit operator T?` is declared on an
    // UNCONSTRAINED T, so `T?` is just `T` in IL and a None comes back as default(T), which then
    // widens into a Nullable<T> whose HasValue is TRUE — Swift's nil would reach the consumer as an
    // empty-but-present value (a zero-length byte[], the Swift epoch) it cannot tell from a real
    // one. Branch on the carrier's discriminator, which is the only thing that carries None.
    public (string?, bool) Visit(DataProjection p) =>
        ($"({_resultExpr}?.HasValue == true ? {_resultExpr}.Some.ToByteArray() : null)", true);
    public (string?, bool) Visit(NativeRemappedProjection p) =>
        ($"({_resultExpr}?.HasValue == true ? ({p.PublicType}?){_resultExpr}.Some.{p.ToConversionMethod}() : null)", true);
    // requiresDisposal is true here for the same reason as the value-type DefaultCast arms below:
    // it binds the carrier to a local before the two reads, so the accessor is invoked once.
    public (string?, bool) Visit(DateProjection p) =>
        ($"({_resultExpr}?.HasValue == true ? (System.DateTimeOffset?){DateProjection.SwiftEpoch}.AddSeconds({_resultExpr}.Some) : null)", true);
    public (string?, bool) Visit(ClosureProjection p) => (null, false);
    // ObjC types: Swift @_cdecl wrapper returns passRetained (+1).
    // ownsReference=true transfers +1 ownership to the wrapper without extra DangerousRetain.
    public (string?, bool) Visit(ObjCBridgedProjection p) =>
        ($"({_resultExpr} == IntPtr.Zero ? null : {MarshallingHelpers.FormatObjCBridgeCall(p.PublicType, _resultExpr, ownsReference: true)})", false);
    public (string?, bool) Visit(ObjCBridgeableProjection p) =>
        ($"({_resultExpr} == IntPtr.Zero ? null : {p.BridgeReadExpression(_resultExpr, ownsReference: true)})", false);
    public (string?, bool) Visit(ArrayProjection p) =>
        AccessorGetterConversionVisitor.OptionalContainerGetterConversion(p, _resultExpr);
    public (string?, bool) Visit(DictionaryProjection p) =>
        AccessorGetterConversionVisitor.OptionalContainerGetterConversion(p, _resultExpr);
    public (string?, bool) Visit(SetProjection p) =>
        AccessorGetterConversionVisitor.OptionalContainerGetterConversion(p, _resultExpr);

    // Existential/non-frozen struct: accessor already returns the projected type — no conversion needed
    public (string?, bool) Visit(ExistentialProjection p) => (null, false);
    public (string?, bool) Visit(NonFrozenStructProjection p) => (null, false);

    // Reference class types: accessor returns IntPtr (nullable pointer ABI), convert to T?
    // Swift @_cdecl wrapper returns passRetained (+1). ClassProjection: SwiftClassHandle takes ownership.
    // ObjCRooted: ownsReference=true transfers +1 to wrapper without extra DangerousRetain.
    public (string?, bool) Visit(ClassProjection p) =>
        ($"({_resultExpr} == IntPtr.Zero ? null : ({p.PublicType})SwiftMarshal.MarshalFromSwiftObject<{p.MarshalFromSwiftType}>({_resultExpr}))", false);
    // KeyPath family: same shape as ClassProjection. Swift @_cdecl wrapper returns
    // passRetained on the Some path; the SafeHandle-derived wrapper adopts the retain
    // via NewFromPayload. Use the public typed wrapper (Swift.KeyPath<TRoot,TValue> etc.).
    public (string?, bool) Visit(KeyPathProjection p) =>
        ($"({_resultExpr} == IntPtr.Zero ? null : ({p.PublicType})SwiftMarshal.MarshalFromSwiftObject<{p.MarshalFromSwiftType}>({_resultExpr}))", false);
    public (string?, bool) Visit(ObjCRootedClassProjection p) =>
        ($"({_resultExpr} == IntPtr.Zero ? null : {MarshallingHelpers.FormatObjCBridgeCall(p.PublicType, _resultExpr, ownsReference: true)})", false);

    // Generic param: a decomposed getter (UsesCdeclPropertyWrapper + IsDecomposed) already returns
    // TValue? from its (payload, hasValue) buffers, so there is nothing to convert. Any other route
    // (a direct Swift-convention getter, a subscript) returns the SwiftOptional<TValue> carrier,
    // which owns a +1 of the payload: reading it through the implicit TValue? conversion copies the
    // payload out and abandons the carrier to its finalizer, so the payload's release waits on a GC.
    // Bind it (requiresDisposal) and copy the value out of it, so the carrier is released on return.
    // `.Some` is an independent copy, so it outlives the carrier.
    public (string?, bool) Visit(BlittableProjection p) => p.IsGenericParameter
        ? (_optionalIsDecomposed ? (null, false) : ($"({_resultExpr}?.HasValue == true ? {_resultExpr}.Some : default)", true))
        : DefaultCast(p);
    public (string?, bool) Visit(BoolProjection p) => DefaultCast(p);
    public (string?, bool) Visit(SimpleEnumProjection p) => DefaultCast(p);
    public (string?, bool) Visit(FrozenWithMemoryProjection p) => DefaultCast(p);
    public (string?, bool) Visit(AsyncProjection p) => DefaultCast(p);
    public (string?, bool) Visit(OptionalProjection p) => DefaultCast(p);
    public (string?, bool) Visit(TupleProjection p) => DefaultCast(p);
    public (string?, bool) Visit(ResultProjection p) => DefaultCast(p);

    // Use explicit HasValue/Some check instead of implicit operator cast.
    // The implicit operator T?(SwiftOptional<T>) is broken for value types:
    // T is unconstrained, so T? in IL is T (not Nullable<T>). default(T) returns 0/false
    // instead of null, causing None to appear as Some(0).
    // Note: `default` resolves to null for concrete Nullable<T> (int?, bool?, etc.) but
    // to default(T) for unconstrained generic T? — the generic case is a known limitation.
    private (string?, bool) DefaultCast(ITypeProjection inner) =>
        ($"({_resultExpr}?.HasValue == true ? ({inner.PublicType}?){_resultExpr}.Some : default)", true);
}

/// <summary>
/// Shared visitor for setter conversion dispatch in property and subscript accessors.
/// Replaces duplicated switches in PropertyHandler and SubscriptHandler.
/// </summary>
internal class AccessorSetterConversionVisitor : IProjectionVisitor<(string? conversion, bool requiresDisposal)>
{
    private readonly string _valueExpr;
    public AccessorSetterConversionVisitor(string valueExpr) => _valueExpr = valueExpr;

    public (string?, bool) Visit(StringProjection p) => ($"new SwiftString({_valueExpr})", true);
    public (string?, bool) Visit(DataProjection p) => ($"Swift.Foundation.Data.FromByteArray({_valueExpr})", false);
    public (string?, bool) Visit(NativeRemappedProjection p) => (
        p.FromFactoryMethod != null
            ? $"{p.SwiftWrapperType}.{p.FromFactoryMethod}({_valueExpr})"
            : $"new {p.SwiftWrapperType}({_valueExpr})",
        p.RequiresDisposal);
    public (string?, bool) Visit(DateProjection p) => ($"({_valueExpr} - {DateProjection.SwiftEpoch}).TotalSeconds", false);
    public (string?, bool) Visit(ArrayProjection p) => ArraySetterConversion(p, _valueExpr);
    public (string?, bool) Visit(DictionaryProjection p) => DictSetterConversion(p, _valueExpr);
    public (string?, bool) Visit(SetProjection p) => SetSetterConversion(p, _valueExpr);
    public (string?, bool) Visit(OptionalProjection p) => OptionalSetterConversion(p, _valueExpr);

    // Passthrough — no conversion needed
    public (string?, bool) Visit(BlittableProjection p) => (null, false);
    public (string?, bool) Visit(BoolProjection p) => (null, false);
    public (string?, bool) Visit(SimpleEnumProjection p) => (null, false);
    public (string?, bool) Visit(ClassProjection p) => (null, false);
    public (string?, bool) Visit(NonFrozenStructProjection p) => (null, false);
    public (string?, bool) Visit(FrozenWithMemoryProjection p) => (null, false);
    public (string?, bool) Visit(ExistentialProjection p) => (null, false);
    public (string?, bool) Visit(ClosureProjection p) => (null, false);
    public (string?, bool) Visit(AsyncProjection p) => (null, false);
    public (string?, bool) Visit(ObjCBridgedProjection p) => (null, false);
    public (string?, bool) Visit(ObjCBridgeableProjection p) => (null, false);
    public (string?, bool) Visit(ObjCRootedClassProjection p) => (null, false);
    public (string?, bool) Visit(TupleProjection p) => (null, false);
    public (string?, bool) Visit(ResultProjection p) => (null, false);
    public (string?, bool) Visit(KeyPathProjection p) => (null, false);

    // --- Shared setter helpers ---

    internal static (string?, bool) ArraySetterConversion(ArrayProjection arr, string valueExpr)
    {
        // ObjC bridge: create NSArray and dispose after use. PropertyHandler extracts .Handle
        // via the ObjC container bridge path when requiresDisposal=true.
        // For nested containers (e.g., [[URL]]), recursively convert inner elements.
        // Leaf ObjCBridgeable elements (NSUrl) are already NSObject — no inner conversion.
        // Note: inner wrappers created in Select() rely on GC — single-expression accessor
        // context has no statement boundary for using/try-finally.
        if (arr.UsesObjCContainerBridge)
        {
            if (arr.ElementProjection is ArrayProjection or DictionaryProjection or SetProjection
                && arr.ElementProjection.UsesObjCContainerBridge)
            {
                var innerConv = arr.ElementProjection.GetParameterElementConversion("e");
                if (innerConv != null)
                    return ($"Foundation.NSArray.FromNSObjects(global::System.Linq.Enumerable.ToArray(global::System.Linq.Enumerable.Select({valueExpr}, e => (Foundation.NSObject){innerConv})))", true);
            }
            // Leaf elements go through the projection's own expression rather than a bare ToArray():
            // an element that is already an NSObject is passed straight through, while an Apple typed
            // enum — a C# enum, not an NSObject — is converted to its NSString constant first.
            return ($"Foundation.NSArray.FromNSObjects({arr.ObjCLeafElementArrayExpr(valueExpr)})", true);
        }

        // Existential elements ride the owned (+1) carrier (stride-correct type + owned mint): the
        // SwiftArray store + its value-witness destroy balance an independent retain rather than
        // over-releasing the proxy's sole +1. No-op for non-existential elements; mirrors the forward
        // ArrayProjection param path. The exclusion list (Class/KeyPath/NonFrozenStruct/ObjCRooted) still
        // returns null so the container holds typed wrappers directly (struct-by-value / nil-ptr ABI).
        var rawElem = ExistentialElementCarrier.CarrierType(arr.ElementProjection, arr.ElementProjection.MarshalFromSwiftType);
        var elemConv = arr.ElementProjection is ClassProjection or KeyPathProjection or NonFrozenStructProjection or ObjCRootedClassProjection
            ? null
            : ExistentialElementCarrier.ParamConversion(arr.ElementProjection, "e");
        if (elemConv != null)
            return ($"SwiftArray<{rawElem}>.FromEnumerable({CollectionElementSelect.Elements(valueExpr, "e => " + elemConv, arr.ElementProjection)})", true);
        return ($"SwiftArray<{rawElem}>.FromEnumerable({valueExpr})", true);
    }

    internal static (string?, bool) DictSetterConversion(DictionaryProjection dict, string valueExpr)
    {
        // ObjC bridge: create NSDictionary and dispose after use. PropertyHandler extracts .Handle.
        // A dictionary holding Swift objects is built from their own handles, adopted at +1.
        if (dict.HandlesDictionary(valueExpr) is { } byHandles)
            return (byHandles, true);
        if (dict.UsesObjCContainerBridge)
        {
            return (dict.OnePassNSDictionary(valueExpr), true);
        }

        // Keys can never be existential (`any P` is not Hashable), so only the VALUE rides the owned
        // carrier; no-op for non-existential values. Mirrors the forward DictionaryProjection param path.
        var rawK = dict.KeyProjection.MarshalFromSwiftType;
        var rawV = ExistentialElementCarrier.CarrierType(dict.ValueProjection, dict.ValueProjection.MarshalFromSwiftType);
        var keyConv = dict.KeyProjection is ClassProjection or KeyPathProjection or NonFrozenStructProjection or ObjCRootedClassProjection
            ? null
            : dict.KeyProjection.GetParameterElementConversion("kvp.Key");
        var valConv = dict.ValueProjection is ClassProjection or KeyPathProjection or NonFrozenStructProjection or ObjCRootedClassProjection
            ? null
            : ExistentialElementCarrier.ParamConversion(dict.ValueProjection, "kvp.Value");
        if (keyConv != null || valConv != null)
        {
            var keyExpr = keyConv ?? "kvp.Key";
            var valExpr = valConv ?? "kvp.Value";
            return ($"SwiftDictionary<{rawK}, {rawV}>.FromDictionary({(valConv != null ? CollectionElementSelect.ConsumedPairs(valueExpr, $"kvp => new KeyValuePair<{rawK}, {rawV}>({keyExpr}, {valExpr})", dict.KeyProjection, dict.ValueProjection) : CollectionElementSelect.Pairs(valueExpr, $"kvp => new KeyValuePair<{rawK}, {rawV}>({keyExpr}, {valExpr})", dict.KeyProjection, dict.ValueProjection))})", true);
        }
        return ($"SwiftDictionary<{rawK}, {rawV}>.FromDictionary({valueExpr})", true);
    }

    internal static (string?, bool) SetSetterConversion(SetProjection set, string valueExpr)
    {
        // ObjC bridge: create NSSet and dispose after use. PropertyHandler extracts .Handle.
        // For nested containers (e.g., Set<[URL]>), recursively convert inner elements.
        if (set.UsesObjCContainerBridge)
        {
            if (set.ElementProjection is ArrayProjection or DictionaryProjection or SetProjection
                && set.ElementProjection.UsesObjCContainerBridge)
            {
                var innerConv = set.ElementProjection.GetParameterElementConversion("e");
                if (innerConv != null)
                    return (ObjCContainerBridgeOwner.NewSet($"global::System.Linq.Enumerable.ToArray(global::System.Linq.Enumerable.Select({valueExpr}, e => (Foundation.NSObject){innerConv}))"), true);
            }
            // Same leaf rule as the array twin — see ArraySetterConversion.
            return (ObjCContainerBridgeOwner.NewSet(set.ObjCLeafElementArrayExpr(valueExpr)), true);
        }

        // Existential elements ride the owned (+1) carrier; no-op for non-existential. Mirrors the
        // forward SetProjection param path (and the exclusion list keeps typed-wrapper-by-value).
        var rawElem = ExistentialElementCarrier.CarrierType(set.ElementProjection, set.ElementProjection.MarshalFromSwiftType);
        var elemConv = set.ElementProjection is ClassProjection or KeyPathProjection or NonFrozenStructProjection or ObjCRootedClassProjection
            ? null
            : ExistentialElementCarrier.ParamConversion(set.ElementProjection, "e");
        if (elemConv != null)
            return ($"SwiftSet<{rawElem}>.FromEnumerable({CollectionElementSelect.Elements(valueExpr, "e => " + elemConv, set.ElementProjection)})", true);
        return ($"SwiftSet<{rawElem}>.FromEnumerable({valueExpr})", true);
    }

    /// <summary>
    /// The accessor argument for a setter conversion bound to the <c>using</c> local
    /// <paramref name="ownerVar"/> (<c>requiresDisposal</c>): the handle of a bridged Objective-C
    /// collection, read off the local that keeps the collection alive across the call (zero for an
    /// optional one that is nil), or the local itself.
    /// </summary>
    internal static string HandleArgument(ITypeProjection projection, string ownerVar) => projection switch
    {
        ArrayProjection { UsesObjCContainerBridge: true }
            or SetProjection { UsesObjCContainerBridge: true }
            or DictionaryProjection { UsesObjCContainerBridge: true } => $"{ownerVar}.Handle",
        OptionalProjection { InnerProjection: ArrayProjection or SetProjection or DictionaryProjection } optional
            when optional.InnerProjection.UsesObjCContainerBridge => $"({ownerVar} is null ? IntPtr.Zero : {ownerVar}.Handle)",
        _ => ownerVar,
    };

    internal static (string?, bool) OptionalSetterConversion(OptionalProjection opt, string valueExpr)
    {
        var inner = opt.InnerProjection;

        // Closure inner — passthrough, accessor methods handle their own marshalling
        if (inner is ClosureProjection)
            return (null, false);

        // Existential inner — passthrough. Optional existentials use nullable interface ABI.
        if (inner is ExistentialProjection)
            return (null, false);

        var optType = inner.MarshalFromSwiftType;

        // ObjC bridge containers use nullable pointer ABI — no SwiftOptional wrapper needed. The
        // conversion is the collection the setter owns, or null for nil (requiresDisposal=true): the
        // caller binds it to a `using` local and passes its handle (HandleArgument), so the
        // collection lives until the accessor has taken its own reference and is released then,
        // rather than being left to a finalizer the moment its handle is read.
        if (inner.UsesObjCContainerBridge)
        {
            var (collection, _) = inner switch
            {
                ArrayProjection arrBridge => ArraySetterConversion(arrBridge, $"{valueExpr}Val"),
                DictionaryProjection dictBridge => DictSetterConversion(dictBridge, $"{valueExpr}Val"),
                SetProjection setBridge => SetSetterConversion(setBridge, $"{valueExpr}Val"),
                _ => (null, false),
            };
            if (collection != null)
                return ($"({valueExpr} is {{}} {valueExpr}Val ? {collection} : null)", true);
        }

        // Container inner (Array, Dictionary, Set) — wrap with full container creation. The
        // optional stores a copy, so the container built here is consumed rather than left to
        // its finalizer holding its storage and every element reference in it.
        if (inner is ArrayProjection arr)
        {
            var (arrConv, _) = ArraySetterConversion(arr, $"{valueExpr}Val");
            return ($"({valueExpr} is {{}} {valueExpr}Val ? SwiftOptional<{optType}>.NewSomeConsuming({arrConv}) : SwiftOptional<{optType}>.NewNone())", true);
        }
        if (inner is DictionaryProjection dict)
        {
            var (dictConv, _) = DictSetterConversion(dict, $"{valueExpr}Val");
            return ($"({valueExpr} is {{}} {valueExpr}Val ? SwiftOptional<{optType}>.NewSomeConsuming({dictConv}) : SwiftOptional<{optType}>.NewNone())", true);
        }
        if (inner is SetProjection set)
        {
            var (setConv, _) = SetSetterConversion(set, $"{valueExpr}Val");
            return ($"({valueExpr} is {{}} {valueExpr}Val ? SwiftOptional<{optType}>.NewSomeConsuming({setConv}) : SwiftOptional<{optType}>.NewNone())", true);
        }

        // Class/NonFrozenStruct/KeyPath inner — pass the public type as-is. The KeyPath
        // wrappers implement ISwiftObject.MarshalToSwift so SwiftOptional<KeyPath<R,V>>
        // serialises the +retained pointer into the optional payload buffer correctly.
        if (inner is ClassProjection or KeyPathProjection or NonFrozenStructProjection)
            return ($"({valueExpr} is {{}} {valueExpr}Val ? SwiftOptional<{optType}>.NewSome({valueExpr}Val) : SwiftOptional<{optType}>.NewNone())", true);

        // ObjC bridged/bridgeable inner — nullable pointer ABI, no SwiftOptional wrapper needed.
        // An Apple typed-enum inner is a C# enum with no Handle: convert to its NSString constant.
        if (inner is ObjCBridgeableProjection bridgeableInner)
            return ($"({valueExpr} is {{}} {valueExpr}Val ? {bridgeableInner.BridgeWriteExpression($"{valueExpr}Val")}.Handle : IntPtr.Zero)", false);
        if (inner is ObjCBridgedProjection)
            return ($"({valueExpr} is {{}} {valueExpr}Val ? {valueExpr}Val.Handle : IntPtr.Zero)", false);

        // ObjC-rooted inner — pass as-is
        if (inner is ObjCRootedClassProjection)
            return ($"({valueExpr} is {{}} {valueExpr}Val ? SwiftOptional<{optType}>.NewSome({valueExpr}Val) : SwiftOptional<{optType}>.NewNone())", true);

        // Element conversion (String, NativeRemapped, etc.)
        var innerConv = inner.GetParameterElementConversion($"{valueExpr}Val");
        if (innerConv != null)
            return ($"({valueExpr} is {{}} {valueExpr}Val ? SwiftOptional<{optType}>.NewSome({innerConv}) : SwiftOptional<{optType}>.NewNone())", true);

        // Simple inner type (blittable, enum)
        return ($"({valueExpr} is {{}} {valueExpr}Val ? SwiftOptional<{optType}>.NewSome({valueExpr}Val) : SwiftOptional<{optType}>.NewNone())", true);
    }
}
