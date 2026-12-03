// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

namespace BindingsGeneration.ObjC;

public static class ObjCTypeMapper
{
    static ObjCTypeMapper()
    {
        // Mirror ObjCUsingsEmitter's startup assert. The ObjC type-mapping tables this class
        // depends on (pointer/CoreFoundation-ref/primitive/value-type/system-struct/acronym)
        // now live in AppleFrameworkRegistry, loaded from the schema-versioned sibling file
        // objc-type-mappings.json. A failed embed/load would otherwise silently produce empty
        // maps and mis-map every ObjC type to a passthrough name, so fail loud at first touch.
        if (!AppleFrameworkRegistry.HasObjCTypeMappings)
            throw new InvalidOperationException(
                "ObjCTypeMapper requires the folded ObjC type-mapping tables owned by "
                + "AppleFrameworkRegistry (objc-type-mappings.json), but they report empty. "
                + "Ensure the data file is embedded and its schemaVersion matches "
                + $"AppleFrameworkRegistry.ExpectedObjCTypeMappingsSchemaVersion ({AppleFrameworkRegistry.ExpectedObjCTypeMappingsSchemaVersion}).");
    }

    public static string MapType(ObjCTypeRef typeRef, string? declaringClassName = null, HashSet<string>? genericTypeParams = null, Dictionary<string, ObjCTypeRef>? typedefMap = null, Dictionary<string, ObjCTypeRef>? blockTypedefMap = null, HashSet<string>? localProtocolNames = null, HashSet<string>? classProtocolClashNames = null, ICollection<string>? synthesizedProtocolInterfaces = null)
    {
        // 0a. C function pointers and anonymous records → IntPtr
        if (typeRef.IsFunctionPointer || typeRef.IsAnonymousRecord)
            return "IntPtr";

        // 0b. Fixed-size C array (e.g., uint8_t [4] → "byte[4]", NSString *[4] → "string[4]")
        // Must be checked before primitive mapping, which would discard the array size.
        if (typeRef.FixedArraySize is > 0)
        {
            var elementType = MapType(new ObjCTypeRef { Name = typeRef.Name, IsPointer = typeRef.IsPointer, PointeeType = typeRef.PointeeType, IsRecord = typeRef.IsRecord }, declaringClassName, genericTypeParams, typedefMap, localProtocolNames: localProtocolNames, classProtocolClashNames: classProtocolClashNames, synthesizedProtocolInterfaces: synthesizedProtocolInterfaces);
            return $"{elementType}[{typeRef.FixedArraySize}]";
        }

        // 1. Block types
        if (typeRef.IsBlock)
            return MapBlockType(typeRef, genericTypeParams, typedefMap, localProtocolNames, classProtocolClashNames, synthesizedProtocolInterfaces);

        // 1b. An indirection that does not name an ObjC object reference is an address. C spells a
        // record handle (`Ctx *`, `FILE *`), an out-slot (`BOOL *stop`), a C string (`const char *`)
        // and a pointer to an object pointer (`NSString **`) with the same star, and every one of
        // them crosses the boundary as a pointer-sized value. Mapped by the pointee's name instead,
        // the indirection is silently dropped: the callee is handed a copy of the value where it
        // reads an address, a system record names a type C# never declares, and two records that
        // point at each other become a struct layout cycle. IntPtr is the projection this mapper
        // already gives `void *` and function pointers; positions with a richer sound projection
        // (`out T`, a counted array, `out NSError`) claim the parameter before it reaches here.
        if (IsAddressOnlyPointer(typeRef, typedefMap))
            return "IntPtr";

        // 2. instancetype
        if (typeRef.Name == "instancetype")
            return declaringClassName ?? "NSObject";

        // 3. Protocol-qualified id (id<Proto> or id<Proto1, Proto2>)
        if (typeRef.Name == "id" && typeRef.ProtocolQualifications.Count > 0)
        {
            // Multi-protocol: id<Proto1, Proto2> — use the first bindable protocol.
            // Filter out NSObject (implicit in ObjC) and NSFastEnumeration (no .NET binding).
            var protocols = typeRef.ProtocolQualifications
                .Where(p => p != "NSObject" && p != "NSFastEnumeration")
                .ToList();
            if (protocols.Count == 0)
                return "NSObject";
            // A protocol-typed member (parameter / return / property) binds to the protocol's
            // INTERFACE, `IFoo` — for an own protocol AND an SDK one. bgen generates the consumer
            // interface `IFoo` from the `[Protocol] interface Foo` declaration; binding a member to
            // the bare name instead makes bgen pick the generated Model CLASS (`Foo : NSObject`), so
            // a conforming subclass marshals through `GetNSObject<Foo>` and throws an
            // InvalidCastException at runtime. The api-definition contract compile (a plain csc pass
            // over ApiDefinition.cs, before bgen runs) has no bgen-generated `IFoo` in scope, so the
            // emitter writes an empty `interface IFoo {}` forward declaration per own protocol to
            // satisfy this reference (an SDK protocol's interface already ships in the platform
            // assembly). localProtocolNames is consulted only by the direct-protocol-name arm below.
            return RecordSynthesizedProtocolInterface(
                $"I{MapProtocolName(protocols[0], classProtocolClashNames)}", synthesizedProtocolInterfaces);
        }

        // 3b. Typed generic collections: NSArray<T> → T[], NSDictionary<K,V> → NSDictionary<K,V>
        if (typeRef.GenericArgs.Count > 0)
        {
            var mappedGeneric = MapGenericCollectionType(typeRef, declaringClassName, genericTypeParams, typedefMap, blockTypedefMap, localProtocolNames, classProtocolClashNames, synthesizedProtocolInterfaces);
            if (mappedGeneric != null)
                return mappedGeneric;
        }

        // 4. Known pointer types
        if (typeRef.IsPointer && AppleFrameworkRegistry.TryMapObjCPointerType(typeRef.Name, out var mapped))
            return mapped;

        // 5. Special non-pointer types
        if (typeRef.Name == "id")
            return "NSObject";
        if (typeRef.Name == "SEL")
            return "Selector";
        if (typeRef.Name == "Class")
            return "Class";

        // 6. Primitive types (void* → IntPtr, not "void")
        if (typeRef.Name == "void" && typeRef.IsPointer)
            return "IntPtr";
        if (AppleFrameworkRegistry.TryMapObjCPrimitiveType(typeRef.Name, out var primitive))
            return primitive;

        // 7. ObjC lightweight generic type parameters → NSObject
        // Only recognize params declared by the owning class via ObjCTypeParamDecl in the AST.
        // No hardcoded fallback set — avoids cross-type collisions where a generic param name
        // in one class matches a real type name used elsewhere.
        if (genericTypeParams != null && genericTypeParams.Contains(typeRef.Name))
            return "NSObject";

        // 8. CoreFoundation Ref types (typedefs for CF pointers, e.g., CGImageRef → CGImage)
        if (AppleFrameworkRegistry.TryMapCoreFoundationRefType(typeRef.Name, out var cfMapped))
            return cfMapped;

        // 8b. Apple SDK structs the platform assembly already declares keep their PUBLIC (typedef)
        // spelling. This has to run BEFORE the typedef hop below: Foundation spells `NSRange` as
        // `typedef struct _NSRange NSRange;`, and that typedef reaches us through the system-header
        // typedef set, so the hop would rewrite the member's type to the private record tag
        // `_NSRange` — a name Microsoft.iOS never declares, which then fails the resolvability gate
        // and silently drops every member taking one. The tag is an implementation detail of the
        // header; the name the platform binds, and the one a consumer writes, is the typedef.
        // Keyed on the registered system-struct set rather than a "strip a leading underscore"
        // rewrite so it can only ever fire on names we have explicitly claimed — an underscore strip
        // would also fire on an unrelated third-party `_Foo` and resolve it to a `Foo` that does not
        // exist. Deliberately NOT keyed on the broader objcValueTypes set: that one also carries
        // simd_*/MTL* names which de-sugar to scalars today, and claiming those would emit C# type
        // names with no declaration (CS0246 → whole-binding failure).
        if (AppleFrameworkRegistry.IsObjCSystemStruct(typeRef.Name))
            return ApplyDotNetAcronymConvention(typeRef.Name);

        // 8c. Apple SDK enums Microsoft.iOS already binds. Same ordering reason as 8b — an
        // NS_ENUM/NS_OPTIONS typedef is visible in the system-header typedef set, so without this
        // arm the member either de-sugars to the raw integer (losing the enum) or falls through to
        // the bare-name fallback, which the api-definition resolvability gate rejects: enums are not
        // in the Apple SDK type-name provenance set (that collects classes and protocols), so the
        // -fmodules prefix fallback never gets a chance to accept them. The table also carries the
        // acronym convention Microsoft.iOS applies (NSJSONReadingOptions → NSJsonReadingOptions),
        // which a mechanical rename cannot always reproduce (UIControlEvents → UIControlEvent).
        if (AppleFrameworkRegistry.TryMapObjCSystemEnum(typeRef.Name, out var systemEnum))
            return systemEnum;

        // 9. Typedef alias resolution (pre-resolved, single-hop lookup)
        if (typedefMap != null && typedefMap.TryGetValue(typeRef.Name, out var resolved))
        {
            // Preserve pointer from usage when the typedef itself is non-pointer.
            // e.g., typedef NSString BRAlias; usage: BRAlias * → should resolve to NSString *
            if (typeRef.IsPointer && !resolved.IsPointer)
            {
                var withPointer = new ObjCTypeRef
                {
                    Name = resolved.Name,
                    IsPointer = true,
                    Nullability = typeRef.Nullability,
                    ProtocolQualifications = [.. resolved.ProtocolQualifications],
                    GenericArgs = [.. resolved.GenericArgs],
                    BlockReturnType = resolved.BlockReturnType,
                    IsBlock = resolved.IsBlock,
                    // Pointer to a function(-pointer) typedef or an anonymous record: the address
                    // still binds as IntPtr, which only the carried shape flag can tell step 0a.
                    IsFunctionPointer = resolved.IsFunctionPointer,
                    IsAnonymousRecord = resolved.IsAnonymousRecord,
                    IsRecord = resolved.IsRecord,
                };
                withPointer.BlockParams.AddRange(resolved.BlockParams);
                return MapType(withPointer, declaringClassName, genericTypeParams, typedefMap: null, blockTypedefMap: blockTypedefMap, localProtocolNames: localProtocolNames, classProtocolClashNames: classProtocolClashNames, synthesizedProtocolInterfaces: synthesizedProtocolInterfaces);
            }
            return MapType(resolved, declaringClassName, genericTypeParams, typedefMap: null, blockTypedefMap: blockTypedefMap, localProtocolNames: localProtocolNames, classProtocolClashNames: classProtocolClashNames, synthesizedProtocolInterfaces: synthesizedProtocolInterfaces);
        }

        // 10. Block typedef name resolution (e.g., TypeNotificationBlock → Action<string, Type>)
        if (blockTypedefMap != null && blockTypedefMap.TryGetValue(typeRef.Name, out var blockResolved))
            return MapBlockType(blockResolved, genericTypeParams, typedefMap, localProtocolNames, classProtocolClashNames, synthesizedProtocolInterfaces);

        // 10b. A member typed directly by an own-protocol name (e.g. `QRNAnnotation *`, parsed
        // without an `id<…>` qualification) binds to the protocol INTERFACE, exactly like the id<>
        // form in step 3. Without this it falls through to the bare fallback below and bgen picks
        // the generated Model CLASS → the same conforming-subclass InvalidCastException. Resolved at
        // contract-compile time against the empty `interface IFoo {}` forward declaration the
        // emitter writes for each own protocol.
        if (localProtocolNames != null && localProtocolNames.Contains(typeRef.Name))
            return RecordSynthesizedProtocolInterface(
                $"I{MapProtocolName(typeRef.Name, classProtocolClashNames)}", synthesizedProtocolInterfaces);

        // 11. ObjC-to-.NET naming convention fallback (NS-prefix only)
        return ApplyDotNetAcronymConvention(typeRef.Name);
    }

    /// <summary>
    /// Records an <c>I</c>-prefixed name that <see cref="MapType"/> synthesized for a protocol
    /// reference, and returns it unchanged.
    /// <para>
    /// The <c>I</c> prefix is an emitter invention: a protocol-typed member binds to the protocol's
    /// INTERFACE (<c>IFoo</c>), not the bare name. That makes an emitted name ambiguous downstream —
    /// <c>ICMUserAttributes</c> is a third-party class whose real name starts with <c>I</c>, while
    /// <c>IUITableViewDelegate</c> is <c>UITableViewDelegate</c> with an <c>I</c> we added. The two
    /// are indistinguishable by spelling, so <see cref="IsApiDefinitionTypeResolvable"/> cannot
    /// safely strip a leading <c>I</c> without knowing which is which.
    /// </para>
    /// <para>
    /// Recording at the point of synthesis is what makes that knowledge exact. The alternative —
    /// re-deriving "would this name have been synthesized?" from a source name — cannot work: it
    /// has to reproduce acronym normalization (<c>NSURLSessionDelegate</c> →
    /// <c>INSUrlSessionDelegate</c>) and the class/protocol clash suffix (<c>Foo</c> →
    /// <c>IFooProtocol</c>), and it has no source name at all for <c>id&lt;Proto&gt;</c> (whose
    /// <c>ObjCTypeRef.Name</c> is literally <c>"id"</c>) or for protocol references nested inside
    /// block parameters and generic arguments. A sink threaded through this class's own recursion
    /// captures every position by construction and cannot drift from the mapping logic, because it
    /// IS the mapping logic.
    /// </para>
    /// </summary>
    private static string RecordSynthesizedProtocolInterface(
        string mappedName, ICollection<string>? synthesizedProtocolInterfaces)
    {
        synthesizedProtocolInterfaces?.Add(mappedName);
        return mappedName;
    }

    /// <summary>
    /// Maps an ObjC class name to its .NET MAUI binding name.
    /// Like MapProtocolName but for class names used in BaseType attributes.
    /// Applies acronym conventions without pointer type semantics
    /// (NSString stays NSString, not string).
    /// </summary>
    public static string MapClassName(string name)
    {
        // Check explicit pointer mappings for non-string types
        // (NSString → string is wrong for BaseType, keep NSString)
        if (AppleFrameworkRegistry.TryMapObjCPointerType(name, out var mapped) && mapped != "string" && mapped != "bool")
            return mapped;

        return ApplyDotNetAcronymConvention(name);
    }

    /// <summary>
    /// Maps an ObjC protocol name to its .NET MAUI binding convention name.
    /// E.g., NSURLSessionTaskDelegate → NSUrlSessionTaskDelegate, NSXPCListenerDelegate → NSXpcListenerDelegate.
    /// </summary>
    public static string MapProtocolName(string name) => ApplyDotNetAcronymConvention(name);

    /// <summary>
    /// Like <see cref="MapProtocolName(string)"/>, but applies the class/protocol disambiguation
    /// suffix. When an ObjC name exists as BOTH a class and a protocol in the same module, the two
    /// are distinct runtime entities that share a spelling; the class keeps the bare managed name
    /// (it carries the load-bearing superclass) and the protocol's managed interface is renamed
    /// <c>{Name}Protocol</c> (the canonical dotnet/macios convention, e.g. <c>NSAccessibilityElement</c>
    /// the class + <c>NSAccessibilityElementProtocol</c>). The native selector mapping is preserved
    /// separately via <c>[Protocol(Name = "...")]</c> on the renamed declaration.
    /// <paramref name="classProtocolClashNames"/> is the precomputed set of clashing names.
    /// </summary>
    public static string MapProtocolName(string name, HashSet<string>? classProtocolClashNames)
    {
        var mapped = ApplyDotNetAcronymConvention(name);
        return classProtocolClashNames != null && classProtocolClashNames.Contains(name)
            ? $"{mapped}Protocol"
            : mapped;
    }

    /// <summary>
    /// Applies .NET naming convention to ObjC type names: NSXPC* → NSXpc*, NSURL* → NSUrl*,
    /// etc. Only triggers on NS-prefixed names — other framework prefixes (CB, CG, AV, ...)
    /// keep their original casing because Microsoft.iOS does not apply the convention there.
    /// Acronym casing pairs live in AppleFrameworkRegistry (objc-type-mappings.json),
    /// ordered longer-first so substring overlaps (HTTPS contains HTTP) resolve correctly.
    /// </summary>
    internal static string ApplyDotNetAcronymConvention(string name)
    {
        if (!name.StartsWith("NS", StringComparison.Ordinal))
            return name;
        var result = name;
        foreach (var (objc, dn) in AppleFrameworkRegistry.ObjCAcronymConventions)
        {
            if (result.Contains(objc, StringComparison.Ordinal))
                result = result.Replace(objc, dn, StringComparison.Ordinal);
        }
        return result;
    }

    /// <summary>
    /// Reverses <see cref="ApplyDotNetAcronymConvention"/> for SDK-name lookups: takes a
    /// .NET-cased managed name and recovers the original ObjC acronym casing so the name
    /// can be looked up in <c>appleSdkTypeNames</c> (which stores raw clang AST names).
    /// </summary>
    internal static string ReverseDotNetAcronymConvention(string mappedName)
    {
        var result = mappedName;
        foreach (var (objc, dn) in AppleFrameworkRegistry.ObjCAcronymConventions)
        {
            if (result.Contains(dn, StringComparison.Ordinal))
                result = result.Replace(dn, objc, StringComparison.Ordinal);
        }
        return result;
    }

    /// <summary>
    /// Returns a formatted generic type hint for a type with GenericArgs, or null if none.
    /// E.g., NSArray&lt;NSString *&gt; → "Element type: string"
    ///       NSDictionary&lt;NSString *, NSNumber *&gt; → "Key type: string, Value type: NSNumber"
    /// </summary>
    public static string? FormatGenericTypeHint(ObjCTypeRef typeRef, string? declaringClassName = null, HashSet<string>? genericTypeParams = null, Dictionary<string, ObjCTypeRef>? typedefMap = null, Dictionary<string, ObjCTypeRef>? blockTypedefMap = null)
    {
        if (typeRef.GenericArgs.Count == 0)
            return null;

        // For generic type parameters (e.g., T in NSArray<T>), preserve the original name
        // instead of mapping to NSObject, since the hint is for human readability.
        var mappedArgs = typeRef.GenericArgs
            .Select(a =>
            {
                var mapped = genericTypeParams != null && genericTypeParams.Contains(a.Name)
                    ? a.Name
                    : MapType(a, declaringClassName, genericTypeParams, typedefMap, blockTypedefMap);
                if (a.Nullability == ObjCNullability.Nullable)
                    mapped += " (nullable)";
                else if (a.Nullability == ObjCNullability.Nonnull)
                    mapped += " (nonnull)";
                return mapped;
            })
            .ToList();

        return typeRef.Name switch
        {
            "NSArray" or "NSMutableArray" or "NSSet" or "NSMutableSet" or "NSOrderedSet" or "NSMutableOrderedSet"
                when mappedArgs.Count == 1 => $"Element type: {mappedArgs[0]}",
            "NSDictionary" or "NSMutableDictionary"
                when mappedArgs.Count == 2 => $"Key type: {mappedArgs[0]}, Value type: {mappedArgs[1]}",
            _ => $"Generic args: {string.Join(", ", mappedArgs)}"
        };
    }

    public static Dictionary<string, ObjCTypeRef> BuildBlockTypedefMap(ObjCModule module) =>
        module.Typedefs
            .Where(t => t.UnderlyingType.IsBlock)
            .ToDictionary(t => t.Name, t => t.UnderlyingType);

    public static Dictionary<string, ObjCTypeRef> BuildResolvedTypedefMap(ObjCModule module)
    {
        // Use ResolutionTypedefs (all headers) when available for broader typedef resolution.
        // This resolves external C types (e.g., a C serialization library's pb_type_t → uint_least8_t → byte)
        // that are defined in included headers outside the framework's own Headers directory.
        var sourceTypedefs = module.ResolutionTypedefs ?? module.Typedefs;

        var raw = new Dictionary<string, ObjCTypeRef>();
        var structNames = new HashSet<string>(module.Structs.Select(s => s.Name));

        foreach (var t in sourceTypedefs)
        {
            // Skip block typedefs (emitted as delegates) and struct typedefs (emitted as structs)
            if (t.UnderlyingType.IsBlock || structNames.Contains(t.Name))
                continue;
            raw[t.Name] = t.UnderlyingType;
        }

        // Resolve chains: A → B → NSString* becomes A → NSString*
        var resolved = new Dictionary<string, ObjCTypeRef>();
        foreach (var name in raw.Keys)
        {
            TryResolveTypedefChain(name, raw, out var terminal, out var isConst, out var pointerDepth);
            resolved[name] = ApplyChainQualifiers(terminal, isConst, pointerDepth);
        }
        return resolved;
    }

    /// <summary>
    /// Returns the set of all C# type names that MapType can produce via its built-in mappings
    /// (primitives, pointer types, CoreFoundation refs). Used by emitters to detect unresolvable
    /// passthrough types that would cause compile errors.
    /// </summary>
    public static HashSet<string> BuildKnownMappedTypes()
    {
        var known = new HashSet<string>();
        foreach (var v in AppleFrameworkRegistry.ObjCPrimitiveTypeMappedValues) known.Add(v);
        foreach (var v in AppleFrameworkRegistry.ObjCPointerTypeMappedValues) known.Add(v);
        foreach (var v in AppleFrameworkRegistry.CoreFoundationRefTypeMappedValues) known.Add(v);
        // Types that MapType returns directly (not via dictionaries)
        known.Add("NSObject");
        known.Add("Selector");
        known.Add("Class");
        known.Add("NativeHandle");
        // Apple framework value types (CGPoint, CGRect, NSRange, etc.) — these are
        // recognized everywhere else in the type mapper as well-known Apple value
        // types but reach IsApiDefinitionTypeResolvable as raw passthrough names.
        // Without this, CoreGraphics/CoreLocation/etc. types get rejected under the
        // -fmodules fallback because their prefixes aren't registered as ObjC class
        // prefixes (those frameworks expose only C structs, not ObjC classes).
        foreach (var v in AppleFrameworkRegistry.ObjCValueTypeNames) known.Add(v);
        // The system-struct set is what MapType now claims by name (keeping the public typedef
        // spelling instead of hopping to the private record tag), so the same set has to be known
        // here or the claim would produce a name the resolvability gate still rejects. Almost all
        // of these are already covered by the value-type set above; seeding both keeps the claim
        // and the known-type set from drifting apart as either table grows.
        foreach (var v in AppleFrameworkRegistry.ObjCSystemStructNames) known.Add(v);
        // Apple SDK enums resolve through their framework `using` (Foundation/UIKit/CoreLocation/
        // CoreGraphics) exactly like the value types above, and are likewise invisible to the Apple
        // SDK type-name provenance set, which collects only classes and protocols.
        foreach (var v in AppleFrameworkRegistry.ObjCSystemEnumMappedValues) known.Add(v);
        return known;
    }

    /// <summary>
    /// Checks whether a mapped type name will be resolvable in StructsAndEnums.cs.
    /// <para>
    /// Uses a CamelCase heuristic: ObjC/Apple framework types and module-defined ObjC
    /// structs/enums start uppercase (<c>CGBitmapInfo</c>, <c>UIColor</c>, <c>NSCoder</c>,
    /// <c>SDImagePixelFormat</c>), while C-internal types are snake_case
    /// (<c>pb_wire_type_t</c>, <c>pb_size_t</c>). This is deliberately broader than
    /// <see cref="IsApiDefinitionTypeResolvable"/>: StructsAndEnums.cs <em>emits</em> the
    /// value-type definitions, so a module-local CamelCase struct is resolvable by being
    /// generated alongside, and an Apple value type resolves via its framework <c>using</c>.
    /// The known-Apple-class-prefix set is the wrong gate here — it catalogues ObjC <em>class</em>
    /// prefixes (NS, UI, AR, …) and omits value-type prefixes like <c>CG</c>/<c>CF</c> and every
    /// third-party module prefix, so keying on it would drop legitimate Apple value types
    /// (<c>CGBitmapInfo</c>) and module-defined structs.
    /// </para>
    /// <para>
    /// Per the F24 design review the casing decision keys on the retained <em>source ObjC
    /// identity</em> (<paramref name="sourceObjCName"/>) when threaded through, not the
    /// already-mapped text — the source name is the authoritative origin signal — falling back
    /// to <paramref name="mappedType"/> otherwise.
    /// </para>
    /// </summary>
    public static bool IsTypeResolvable(string mappedType, HashSet<string> knownTypes, string? sourceObjCName = null)
    {
        if (IsKnownMappedOrPatternType(mappedType, knownTypes)) return true;
        // ObjC/Apple framework + module-defined types are CamelCase; C-internal types are snake_case.
        var identity = !string.IsNullOrEmpty(sourceObjCName) ? sourceObjCName : mappedType;
        return identity.Length > 0 && char.IsUpper(identity[0]);
    }

    /// <summary>
    /// Checks whether a mapped type name will be resolvable in ApiDefinition.cs.
    /// Source-aware: uses Apple SDK type names collected during parsing to distinguish
    /// Apple framework types (available via .NET iOS bindings) from third-party types
    /// (not available). When <paramref name="appleSdkTypeNames"/> is null (e.g.
    /// <c>-fmodules</c> mode where SDK types are loaded from precompiled module files
    /// and never expanded into the AST), falls back to the known Apple framework ObjC
    /// class prefix list registered in <see cref="AppleFrameworkRegistry"/>. The bare
    /// "any uppercase letter" rule is too permissive there: under -fmodules a
    /// a cross-framework type referenced from a sibling xcframework
    /// would otherwise pass the check and produce CS0246 at compile time.
    /// <para>
    /// <paramref name="synthesizedProtocolInterfaces"/> is the set of <c>I</c>-prefixed names
    /// <see cref="MapType"/> synthesized while mapping the type(s) under test (see
    /// <see cref="RecordSynthesizedProtocolInterface"/>). It gates the leading-<c>I</c> strip: only
    /// an <c>I</c> the emitter itself added may be stripped. Without it the strip accepts any
    /// third-party name whose tail happens to start with an Apple prefix — <c>ICMUserAttributes</c>
    /// strips to <c>CMUserAttributes</c>, matches CoreMedia's <c>CM</c>, and is emitted as though it
    /// were an Apple type, producing CS0246 in the api-definition contract compile and failing the
    /// whole binding with SWIFTBIND113. That defeats the exact purpose of this fallback.
    /// </para>
    /// <para>
    /// The parameter is deliberately <em>required</em>. A call site that forgets it would silently
    /// change whether a member or a property name is reserved, diverging the emission decision from
    /// the dedup replay that mirrors it; making it required turns that mistake into a compile error.
    /// Pass an empty set when no protocol interface can be involved.
    /// </para>
    /// </summary>
    public static bool IsApiDefinitionTypeResolvable(string mappedType, HashSet<string> knownTypes, HashSet<string>? appleSdkTypeNames, IReadOnlySet<string> synthesizedProtocolInterfaces)
    {
        // A wrapper type (Action<…>, Func<…>, NSDictionary<K,V>, NSSet<T>, T[]) is itself a known
        // pattern, but an argument type INSIDE it can still be unresolvable — e.g. a cross-module
        // third-party class with no `using` and no local declaration nested in a block parameter
        // (Action<FXSDKAppLink, NSError>). Accepting the wrapper whole would emit a member whose
        // inner name fails CS0246 in the api-definition contract compile, so resolvability must
        // recurse into the arguments: every argument has to resolve too. Primitive and Apple
        // value-type element names (byte, string, CGRect, …) are in knownTypes, so legitimate
        // wrappers like byte[] and Action<CGRect> are unaffected; ObjC lightweight generic
        // parameters were already mapped to NSObject by MapType before reaching here.
        foreach (var argument in EnumerateTypeArguments(mappedType))
        {
            // The set covers the whole mapped type tree, so nested positions (block params,
            // block returns, generic args) carry their provenance down unchanged.
            if (!IsApiDefinitionTypeResolvable(argument, knownTypes, appleSdkTypeNames, synthesizedProtocolInterfaces))
                return false;
        }

        // Only an `I` this emitter synthesized for a protocol reference may be stripped; a leading
        // `I` that is part of the vendor's own type name must not be.
        var isSynthesizedProtocolInterface =
            mappedType.Length > 1 && mappedType[0] == 'I' && char.IsUpper(mappedType[1])
            && synthesizedProtocolInterfaces.Contains(mappedType);

        if (IsKnownMappedOrPatternType(mappedType, knownTypes)) return true;
        // Check Apple SDK types: classes and protocols declared in Apple SDK headers
        if (appleSdkTypeNames != null && appleSdkTypeNames.Count > 0)
        {
            if (ContainsAppleSdkType(appleSdkTypeNames, mappedType)) return true;
            // Protocol interfaces have I prefix (e.g., ICTTelephonyNetworkInfoDelegate → CTTelephonyNetworkInfoDelegate)
            if (isSynthesizedProtocolInterface
                && ContainsAppleSdkType(appleSdkTypeNames, mappedType[1..])) return true;
            return false;
        }
        // -fmodules fallback: only accept names whose head matches a known Apple
        // framework ObjC class prefix.
        if (mappedType.Length == 0 || !char.IsUpper(mappedType[0])) return false;
        if (AppleFrameworkRegistry.TypeNameStartsWithKnownObjCPrefix(mappedType)) return true;
        // Protocol interface form: an emitter-synthesized I on an Apple class prefix
        // (e.g. IUITableViewDelegate -> UITableViewDelegate). Note this branch is only reached
        // when the FULL name did not already match a prefix, so names like INSObjectProtocol
        // never arrive here — "IN" is Intents' own registered prefix and matches one line above.
        if (isSynthesizedProtocolInterface
            && AppleFrameworkRegistry.TypeNameStartsWithKnownObjCPrefix(mappedType[1..]))
            return true;
        return false;
    }

    /// <summary>
    /// Checks if a mapped C# type name exists in the Apple SDK type names set.
    /// The SDK set stores raw ObjC names (e.g., NSURLSessionDelegate, NSXPCConnection) but the
    /// mapped name uses .NET acronym convention (NSUrlSessionDelegate, NSXpcConnection), so we
    /// also try the reverse-renamed form.
    /// </summary>
    private static bool ContainsAppleSdkType(HashSet<string> appleSdkTypeNames, string mappedName)
    {
        if (appleSdkTypeNames.Contains(mappedName)) return true;
        var objcName = ReverseDotNetAcronymConvention(mappedName);
        if (!string.Equals(objcName, mappedName, StringComparison.Ordinal) && appleSdkTypeNames.Contains(objcName)) return true;
        return false;
    }

    /// <summary>
    /// Yields the top-level type arguments of a mapped C# type string so the resolvability gate can
    /// recurse into them: the element of an array (<c>T[]</c> / <c>T[16]</c> → <c>T</c>) or the
    /// generic arguments of a constructed type (<c>Action&lt;A, B&lt;C&gt;&gt;</c> → <c>A</c>,
    /// <c>B&lt;C&gt;</c>), split on top-level commas so a nested generic stays intact (the recursion
    /// descends into it). A non-generic, non-array name yields nothing. Each yielded substring is
    /// strictly shorter than the input, so the recursing caller terminates.
    /// </summary>
    private static IEnumerable<string> EnumerateTypeArguments(string mappedType)
    {
        if (string.IsNullOrEmpty(mappedType)) yield break;

        // Array element: "T[]" / "T[16]" → "T" (the element may itself be generic — recursion handles it).
        if (mappedType[^1] == ']')
        {
            var open = mappedType.LastIndexOf('[');
            if (open > 0)
                yield return mappedType[..open];
            yield break;
        }

        // Constructed generic: "Outer<A, B<C>>" → ["A", "B<C>"]; split on depth-0 commas only.
        if (mappedType[^1] == '>')
        {
            var lt = mappedType.IndexOf('<');
            if (lt <= 0) yield break;
            var inner = mappedType.Substring(lt + 1, mappedType.Length - lt - 2);
            var depth = 0;
            var start = 0;
            for (var i = 0; i < inner.Length; i++)
            {
                switch (inner[i])
                {
                    case '<': depth++; break;
                    case '>': depth--; break;
                    case ',' when depth == 0:
                        yield return inner[start..i].Trim();
                        start = i + 1;
                        break;
                }
            }
            yield return inner[start..].Trim();
        }
    }

    private static bool IsKnownMappedOrPatternType(string mappedType, HashSet<string> knownTypes)
    {
        if (knownTypes.Contains(mappedType)) return true;
        // Action/Func delegate types (from block mappings)
        if (mappedType.StartsWith("Action", StringComparison.Ordinal) ||
            mappedType.StartsWith("Func<", StringComparison.Ordinal)) return true;
        // Array types (from fixed-size C arrays and typed NSArray<T>, e.g., "byte[]", "NSUrl[]")
        if (mappedType.EndsWith("]", StringComparison.Ordinal)) return true;
        // Typed generic collections: NSDictionary<K,V>, NSSet<T>
        if (mappedType.StartsWith("NSDictionary<", StringComparison.Ordinal) ||
            mappedType.StartsWith("NSSet<", StringComparison.Ordinal)) return true;
        return false;
    }

    public static bool IsNullableAttribute(ObjCTypeRef typeRef) =>
        typeRef.Nullability == ObjCNullability.Nullable;

    public static bool IsNSErrorOutParameter(ObjCTypeRef typeRef) =>
        typeRef.Name == "NSError"
        && typeRef.IsPointer
        && typeRef.PointeeType is { Name: "NSError", IsPointer: true };

    /// <summary>
    /// Detects whether a parameter type is a pointer to a value type (primitive, struct, enum),
    /// which should be emitted as an <c>out</c> parameter in C# bindings.
    /// Examples: <c>BOOL *</c> → <c>out bool</c>, <c>CGPoint *</c> → <c>out CGPoint</c>.
    /// ObjC object pointers (e.g., <c>NSObject *</c>) return false — they are references, not out-params.
    /// Double pointers (e.g., <c>NSError **</c>) also return false — they have their own handling.
    /// </summary>
    public static bool IsValueTypePointerParameter(ObjCTypeRef typeRef) =>
        IsValueTypePointerParameter(typeRef, typedefMap: null, enumNames: null);

    /// <summary>
    /// Overload that resolves through typedefs and recognizes enum types as value types.
    /// <paramref name="typedefMap"/> resolves typedef'd names (e.g., MyErrorCode → NSInteger).
    /// <paramref name="enumNames"/> is the set of enum type names defined in the module.
    /// </summary>
    public static bool IsValueTypePointerParameter(ObjCTypeRef typeRef, Dictionary<string, ObjCTypeRef>? typedefMap, HashSet<string>? enumNames) =>
        !HasConstPointee(typeRef, typedefMap) && IsValueTypePointerShape(typeRef, typedefMap, enumNames);

    /// <summary>
    /// The const-qualified counterpart of <see cref="IsValueTypePointerParameter"/>: same pointer-to-
    /// value-type shape, but the pointee is <c>const</c>. Such a parameter is an input the callee may
    /// only read, so it must never be projected as a C# <c>out</c> — <c>out</c> zeroes the caller's
    /// storage before the call, which silently destroys the data the callee was meant to read. It is
    /// also the shape a C array argument takes (<c>const CGPoint *points</c> paired with a count), so
    /// callers use this to route the parameter to an array projection or to fail closed.
    /// </summary>
    public static bool IsConstValueTypePointerParameter(ObjCTypeRef typeRef, Dictionary<string, ObjCTypeRef>? typedefMap, HashSet<string>? enumNames) =>
        HasConstPointee(typeRef, typedefMap) && IsValueTypePointerShape(typeRef, typedefMap, enumNames);

    /// <summary>
    /// Whether the pointee is read-only, counting constness a typedef hides. Clang spells
    /// <c>typedef const CGPoint ConstPoint; -m:(ConstPoint *)p</c> as plain <c>ConstPoint *</c>, so
    /// the qualifier survives only on the typedef's own target; reading the parameter's own flag
    /// alone would classify a read-only input as mutable and hand it to the <c>out</c> projection.
    /// Walks the alias chain the same way <see cref="IsValueTypePointerShape"/> does, and stops on a
    /// repeat so a self-referential map cannot spin.
    /// </summary>
    public static bool HasConstPointee(ObjCTypeRef typeRef, Dictionary<string, ObjCTypeRef>? typedefMap) =>
        typeRef.IsConst
        || (TryResolveTypedefChain(typeRef.Name, typedefMap, out _, out var chainIsConst, out _) && chainIsConst);

    /// <summary>
    /// Walks <paramref name="name"/> down its typedef alias chain and reports what it ultimately
    /// names, plus the qualifiers the hops along the way applied. Both reported qualifiers are
    /// STICKY, because only the last hop's type survives a flatten: <c>typedef CGPoint Pt; typedef
    /// const Pt *PtRun;</c> ends at a bare <c>CGPoint</c>, and dropping what the middle alias said
    /// loses exactly the two facts that decide how a pointer parameter is projected — a read-only
    /// pointee that reads as mutable gets an <c>out</c> (zeroing the caller's data before the callee
    /// reads it), and a pointer that reads as a plain value gets bound BY VALUE (handing the callee a
    /// copy in registers where it expects an address). Stops on a repeat so a self-referential map
    /// cannot spin. Returns false when the name is not an alias at all.
    /// </summary>
    static bool TryResolveTypedefChain(
        string name,
        Dictionary<string, ObjCTypeRef>? typedefMap,
        out ObjCTypeRef terminal,
        out bool isConst,
        out int pointerDepth)
    {
        terminal = null!;
        isConst = false;
        pointerDepth = 0;
        if (typedefMap == null || !typedefMap.TryGetValue(name, out var target)) return false;

        var visited = new HashSet<string>(StringComparer.Ordinal) { name };
        while (true)
        {
            if (target.IsConst) isConst = true;

            var depth = PointerDepthOf(target);
            // A `const` an EARLIER hop applied qualified whatever the rest of the chain turned out to
            // be — and if that is a pointer, it is the pointer that is read-only, not the value it
            // addresses. `typedef CGPoint *Ptr; typedef const Ptr ConstPtr;` spells `CGPoint *const`:
            // the callee may still write through it, so it stays a legal single-value out slot and
            // must not be dropped as a read-only input. A hop that spells the star and the qualifier
            // together (`const CGPoint *`) is the opposite case, already told apart by the parser, so
            // only a pointer a hop introduces WITHOUT its own const clears the flag.
            if (depth > 0 && !target.IsConst) isConst = false;
            pointerDepth += depth;

            // Stop on an Apple SDK enum. An NS_ENUM reaches the typedef set as an alias over its
            // storage type, so a library alias that spells the indirection (`typedef CLRegionState
            // *StateRef;`) otherwise flattens to a pointer-to-NSInteger and the enum is gone by the
            // time anything asks what the pointee is. The bare-name mapping keeps these names for
            // itself before it consults the typedef map for the same reason; the walk has to agree
            // with it or the shape test and the projected pointee disagree.
            //
            // Deliberately NOT extended to the system STRUCT set, whose members are spelled the same
            // way (`typedef struct _NSRange NSRange;`). Stopping there too would leave the alias
            // resolving to a value type rather than to the private record tag, and every OTHER reader
            // of this map — struct fields, return types, block parameters, none of which go through
            // the pointer projection — would then map the alias to the value type by NAME and drop
            // the indirection, turning a member that fails the resolvability gate today into one that
            // compiles with a pointer bound by value. The struct spelling this projection actually
            // needs is claimed on the written name in the shape test instead, which no other reader
            // consults.
            if (AppleFrameworkRegistry.IsObjCSystemEnum(target.Name))
                break;

            // Stop on a CoreFoundation ref for the same reason: `CGImageRef` is the handle the
            // bare-name mapping binds to its managed type, and flattening past it to
            // `struct CGImage *` would leave a record pointer where the chain named a handle.
            if (AppleFrameworkRegistry.IsCoreFoundationRefType(target.Name))
                break;

            if (!visited.Add(target.Name) || !typedefMap.TryGetValue(target.Name, out var deeper))
                break;
            target = deeper;
        }
        terminal = target;
        return true;
    }

    /// <summary>
    /// True when the type is an indirection whose pointee is not an ObjC object reference: one or
    /// more stars onto a value or handle (a C record, a primitive, an Apple SDK struct or enum, a
    /// CoreFoundation ref, <c>SEL</c>/<c>Class</c>, an unqualified <c>id</c>), or two or more stars onto anything
    /// else. Counts the stars the use spells and the ones its typedef chain adds, and reads
    /// record-ness from either end of the chain.
    /// </summary>
    static bool IsAddressOnlyPointer(ObjCTypeRef typeRef, Dictionary<string, ObjCTypeRef>? typedefMap)
    {
        var useDepth = PointerDepthOf(typeRef);
        // `id` is already the object reference. The parser flags `id<Proto>` as a pointer too, so
        // only a star on an unqualified `id` addresses a slot holding one.
        if (typeRef.Name == "id")
            return useDepth >= 2 || (useDepth > 0 && typeRef.ProtocolQualifications.Count == 0);
        if (IsValueOrHandleName(typeRef.Name))
            return useDepth > 0;

        if (!TryResolveTypedefChain(typeRef.Name, typedefMap, out var terminal, out _, out var aliasDepth))
            return useDepth >= 2 || (useDepth > 0 && typeRef.IsRecord);

        var depth = useDepth + aliasDepth;
        if (typeRef.IsRecord || terminal.IsRecord || IsValueOrHandleName(terminal.Name))
            return depth > 0;
        return depth >= 2;
    }

    /// <summary>
    /// Names that denote a value, or an opaque handle that is itself the reference, so that any star
    /// written on them addresses storage rather than naming an ObjC object.
    /// </summary>
    static bool IsValueOrHandleName(string name) =>
        name is "void" or "SEL" or "Class"
        || AppleFrameworkRegistry.IsObjCPrimitiveType(name)
        || AppleFrameworkRegistry.IsCoreFoundationRefType(name)
        || AppleFrameworkRegistry.IsObjCSystemStruct(name)
        || AppleFrameworkRegistry.IsObjCSystemEnum(name);

    /// <summary>
    /// How many levels of indirection a single type reference spells. <c>PointeeType</c> is the
    /// marker the parser sets for a directly-written <c>T **</c>, so it counts as a second level on
    /// top of <c>IsPointer</c>.
    /// </summary>
    static int PointerDepthOf(ObjCTypeRef typeRef) =>
        (typeRef.IsPointer ? 1 : 0) + (typeRef.PointeeType != null ? 1 : 0);

    /// <summary>
    /// Bakes the qualifiers a chain walk accumulated back onto the flattened entry, so a later reader
    /// of the resolved map recovers the same facts the walk saw. Depth of two or more is recorded on
    /// <c>PointeeType</c> — the marker the pointer-shape test already reads for a directly-spelled
    /// <c>T **</c> — rather than as a second signal every reader would have to learn.
    /// </summary>
    static ObjCTypeRef ApplyChainQualifiers(ObjCTypeRef terminal, bool isConst, int pointerDepth)
    {
        var result = terminal;
        if (isConst && !result.IsConst)
            result = result with { IsConst = true };
        if (pointerDepth >= 1 && !result.IsPointer)
            result = result with { IsPointer = true };
        if (pointerDepth >= 2 && result.PointeeType == null)
            result = result with { PointeeType = new ObjCTypeRef { Name = result.Name, IsPointer = true } };
        return result;
    }

    /// <summary>
    /// The purely structural half of the value-type-pointer test: does this parameter point at a
    /// single value type (primitive, Apple struct, enum), ignoring constness? Constness decides how
    /// the parameter is projected, not whether it has this shape.
    /// </summary>
    public static bool IsValueTypePointerShape(ObjCTypeRef typeRef, Dictionary<string, ObjCTypeRef>? typedefMap, HashSet<string>? enumNames)
    {
        // Resolve through typedefs FIRST: e.g., typedef NSInteger MyErrorCode; MyErrorCode * → out
        // nint. The alias can also carry the indirection itself (`typedef const CGPoint *PointRun;`
        // used as a bare `PointRun`), and Clang spells such a parameter with the alias name alone —
        // so deciding pointer-ness from the usage only would read a pointer parameter as a plain
        // value and bind the struct BY VALUE, handing the callee a copy in registers where it
        // expects an address.
        var hasAlias = TryResolveTypedefChain(typeRef.Name, typedefMap, out var alias, out _, out var aliasDepth);

        // Exactly one level of indirection, counting what the usage spells and what the chain adds.
        // Anything deeper addresses a pointer rather than a value — `PointRun *` and the directly
        // spelled `NSError **` are the same shape, and neither is an out-param slot for one value.
        if (PointerDepthOf(typeRef) + (hasAlias ? aliasDepth : 0) != 1) return false;

        var effective = hasAlias ? alias : typeRef;

        // Blocks, function pointers, anonymous records are not value type pointers
        if (typeRef.IsBlock || typeRef.IsFunctionPointer || typeRef.IsAnonymousRecord) return false;
        if (effective.IsBlock || effective.IsFunctionPointer || effective.IsAnonymousRecord) return false;
        // id<Protocol> pointers are object types
        if (typeRef.ProtocolQualifications.Count > 0 || effective.ProtocolQualifications.Count > 0) return false;
        // Generic containers (NSArray<T> *) are object types
        if (typeRef.GenericArgs.Count > 0 || effective.GenericArgs.Count > 0) return false;

        var name = effective.Name;

        // void * → IntPtr, not an out param
        if (name == "void") return false;
        // id, Class, SEL — object/meta types, not value type pointers
        if (name is "id" or "Class" or "SEL" or "instancetype") return false;
        // CoreFoundation Ref types (dispatch_queue_t, CGImageRef, etc.) — opaque pointers
        if (AppleFrameworkRegistry.IsCoreFoundationRefType(name)) return false;

        // If it maps to a primitive, it's a value type pointer (e.g., BOOL *, int *, CGFloat *)
        if (AppleFrameworkRegistry.IsObjCPrimitiveType(name)) return true;

        // ObjC object types: known pointer type mappings (NSString *, NSObject *, etc.)
        if (AppleFrameworkRegistry.IsObjCPointerType(name)) return false;

        // Struct types from Apple frameworks (CG*, CL*, MK*, CM*, etc.)
        if (AppleFrameworkRegistry.IsObjCValueType(name)) return true;

        // Apple SDK enums and structs the platform assembly already binds, read on the WRITTEN name
        // as well as the resolved one. Most of the enum vocabulary is absent from the value-type set
        // above, so without this arm a `CLRegionState *` parameter falls out of the pointer-parameter
        // path entirely and the ordinary type mapping binds the enum BY VALUE — the callee is handed
        // a copy in a register where it expects an address, and nothing downstream can see that the
        // signature is wrong. An enum pointee is a value pointee like any other, so it belongs on the
        // same project / `out` / drop logic as a struct or a primitive.
        //
        // The written name matters because both families reach the resolution map as typedefs over
        // their storage: resolving `NSRange *` through it lands on the private record tag `_NSRange`,
        // which nothing claims, so the parameter would leave this path for the same silent by-value
        // bind. These are exactly the two sets the bare-name mapping keeps for itself before it
        // consults the typedef map, so reading them here keeps the shape test and the projected
        // pointee type in agreement.
        if (AppleFrameworkRegistry.IsObjCSystemEnum(name)
            || AppleFrameworkRegistry.IsObjCSystemEnum(typeRef.Name)
            || AppleFrameworkRegistry.IsObjCSystemStruct(typeRef.Name)) return true;

        // Enum types are value types — pointer to enum is an out-param
        // Check both the resolved name (for typedef aliases) and the original name
        if (enumNames != null && (enumNames.Contains(name) || enumNames.Contains(typeRef.Name))) return true;

        return false;
    }

    /// <summary>
    /// Maps a value-type pointer parameter to its C# <c>out</c> type.
    /// E.g., <c>_Bool *</c> → <c>bool</c>, <c>CGPoint *</c> → <c>CGPoint</c>.
    /// Call only after <see cref="IsValueTypePointerParameter"/> returns true.
    /// </summary>
    public static string MapValueTypePointerParameterType(ObjCTypeRef typeRef, Dictionary<string, ObjCTypeRef>? typedefMap = null)
    {
        // Map the pointee (non-pointer version of the type). When the indirection comes from the
        // typedef rather than the usage (`typedef CGPoint *PointRef;` spelled as a bare `PointRef`),
        // the pointee is what the ALIAS names — the alias name on its own still resolves back to the
        // pointer, which would map the parameter to the pointer type instead of the value.
        var pointeeName = !typeRef.IsPointer
            && TryResolveTypedefChain(typeRef.Name, typedefMap, out var aliasTarget, out _, out var aliasDepth)
            && aliasDepth >= 1
                ? aliasTarget.Name
                : typeRef.Name;
        var pointee = new ObjCTypeRef { Name = pointeeName };
        return MapType(pointee, typedefMap: typedefMap);
    }

    static string MapBlockType(ObjCTypeRef typeRef, HashSet<string>? genericTypeParams = null, Dictionary<string, ObjCTypeRef>? typedefMap = null, HashSet<string>? localProtocolNames = null, HashSet<string>? classProtocolClashNames = null, ICollection<string>? synthesizedProtocolInterfaces = null)
    {
        string returnType;
        if (typeRef.BlockReturnType == null)
        {
            returnType = "void";
        }
        else if (BlockReturnMapsToProtocolInterface(typeRef.BlockReturnType, typedefMap, localProtocolNames))
        {
            // A block/delegate that RETURNS a protocol type (`id<Proto>`, or a bare own-protocol
            // name) must bind that return slot to `NSObject`, NOT the protocol interface `IProto`
            // that every other position uses. bgen marshals a block's return value through
            // `Runtime.RetainAndAutoreleaseNSObject(retval)`, whose parameter is `NSObject?`; an
            // `INativeObject` protocol interface is not an `NSObject`, so the generated
            // Trampolines.g.cs fails to compile (CS1503). Block PARAMETER positions are unaffected
            // (bgen reads those via `Runtime.GetINativeObject<IProto>()`), so only the return is
            // widened. Any conforming NSObject the consumer returns still marshals correctly, and
            // widening only in return position preserves the `IProto` binding — and its
            // conforming-subclass InvalidCastException fix — for parameters, properties, and
            // ordinary (non-block) method returns.
            returnType = "NSObject";
        }
        else
        {
            returnType = MapType(typeRef.BlockReturnType, genericTypeParams: genericTypeParams, typedefMap: typedefMap, localProtocolNames: localProtocolNames, classProtocolClashNames: classProtocolClashNames, synthesizedProtocolInterfaces: synthesizedProtocolInterfaces);
        }

        var paramTypes = typeRef.BlockParams.Select(p => MapType(p, genericTypeParams: genericTypeParams, typedefMap: typedefMap, localProtocolNames: localProtocolNames, classProtocolClashNames: classProtocolClashNames, synthesizedProtocolInterfaces: synthesizedProtocolInterfaces)).ToList();

        if (paramTypes.Count > 16)
            return "NSObject";

        if (returnType == "void")
        {
            return paramTypes.Count == 0
                ? "Action"
                : $"Action<{string.Join(", ", paramTypes)}>";
        }

        var allTypes = paramTypes.Append(returnType);
        return $"Func<{string.Join(", ", allTypes)}>";
    }

    /// <summary>
    /// True when a block's return type would map to a protocol INTERFACE (<c>IProto</c>) — an
    /// <c>id&lt;Proto&gt;</c> carrying at least one bindable protocol, or a bare own-protocol name.
    /// Mirrors the two <see cref="MapType"/> arms (protocol-qualified <c>id</c> and direct
    /// own-protocol-name) that emit <c>IProto</c>. Such a return must be widened to <c>NSObject</c>
    /// in block position; see <see cref="MapBlockType"/> for why.
    /// </summary>
    static bool BlockReturnMapsToProtocolInterface(ObjCTypeRef returnType, Dictionary<string, ObjCTypeRef>? typedefMap, HashSet<string>? localProtocolNames)
    {
        // Either form MapType emits `IProto` for, checked WITHOUT a typedef hop:
        //  - `id<Proto>` carrying at least one bindable protocol (mirrors MapType arm 3), and
        //  - a bare own-protocol name, e.g. a block returning `SomeProto *` (mirrors MapType arm 10b).
        // The `id<Proto>` check must run BEFORE any hop: `id` itself resolves through typedefMap to
        // the clang-internal `objc_object` (which carries no protocol qualifications), so hopping
        // first would lose them.
        bool MapsToInterfaceDirectly(ObjCTypeRef t) =>
            (t.Name == "id" && t.ProtocolQualifications.Any(p => p != "NSObject" && p != "NSFastEnumeration"))
            || (localProtocolNames != null && localProtocolNames.Contains(t.Name));

        if (MapsToInterfaceDirectly(returnType))
            return true;

        // A typedef referenced by name — resolve a single hop and re-check BOTH forms, mirroring
        // MapType's typedef-hop arm feeding the protocol-`id` and bare-own-protocol arms. Covers
        // `typedef id<Proto> Alias;` AND `typedef Proto Alias;` (an alias of a bare protocol name);
        // re-checking only the `id<Proto>` form here would let the latter leak `IProto` (CS1503).
        return typedefMap != null
            && typedefMap.TryGetValue(returnType.Name, out var resolved)
            && MapsToInterfaceDirectly(resolved);
    }

    /// <summary>
    /// Maps ObjC generic collection types to their C# equivalents:
    /// - NSArray&lt;T&gt; / NSMutableArray&lt;T&gt; → T[] (when T is a concrete type, not a generic param)
    /// - NSDictionary&lt;K,V&gt; / NSMutableDictionary&lt;K,V&gt; → NSDictionary&lt;K,V&gt; (preserves generic args)
    /// - NSSet&lt;T&gt; / NSMutableSet&lt;T&gt; / NSOrderedSet&lt;T&gt; → NSSet&lt;T&gt; (preserves generic args)
    /// Returns null if the type doesn't qualify for generic mapping (e.g., generic param element type).
    /// </summary>
    private static string? MapGenericCollectionType(ObjCTypeRef typeRef, string? declaringClassName, HashSet<string>? genericTypeParams, Dictionary<string, ObjCTypeRef>? typedefMap, Dictionary<string, ObjCTypeRef>? blockTypedefMap, HashSet<string>? localProtocolNames = null, HashSet<string>? classProtocolClashNames = null, ICollection<string>? synthesizedProtocolInterfaces = null)
    {
        // NSArray<T> / NSMutableArray<T> with a single concrete element type → T[]
        if (typeRef.Name is "NSArray" or "NSMutableArray" && typeRef.GenericArgs.Count == 1)
        {
            var elemArg = typeRef.GenericArgs[0];
            // If element is a generic type parameter (e.g., ObjectType from class decl), fall through to NSObject[]
            // which isn't useful — return null to let normal mapping handle it as plain NSArray.
            if (genericTypeParams != null && genericTypeParams.Contains(elemArg.Name))
                return null;
            var mappedElem = MapType(elemArg, declaringClassName, genericTypeParams, typedefMap, blockTypedefMap, localProtocolNames, classProtocolClashNames, synthesizedProtocolInterfaces);
            // Closures (Action/Func<>) and nested arrays (T[][]) don't implement INativeObject,
            // which is required by bgen's NSArray.FromNSObjects<T>() / CFArray.ArrayFromHandle<T>().
            // Fall back to untyped NSArray for these element types.
            if (mappedElem == "Action" ||
                mappedElem.StartsWith("Action<", StringComparison.Ordinal) ||
                mappedElem.StartsWith("Func<", StringComparison.Ordinal) ||
                mappedElem.EndsWith("[]", StringComparison.Ordinal))
                return null;
            return $"{mappedElem}[]";
        }

        // NSDictionary<K,V> / NSMutableDictionary<K,V> → NSDictionary<K,V>
        // Note: NSDictionary<TKey, TValue> requires INativeObject — can't use mapped types like string.
        // Only emit typed generics when both args are known NS/ObjC object types.
        if (typeRef.Name is "NSDictionary" or "NSMutableDictionary" && typeRef.GenericArgs.Count == 2)
        {
            var keyArg = typeRef.GenericArgs[0];
            var valArg = typeRef.GenericArgs[1];
            if (genericTypeParams != null &&
                (genericTypeParams.Contains(keyArg.Name) || genericTypeParams.Contains(valArg.Name)))
                return null;
            var mappedKey = MapNativeObjectGenericArg(keyArg, declaringClassName, genericTypeParams, typedefMap, blockTypedefMap);
            var mappedVal = MapNativeObjectGenericArg(valArg, declaringClassName, genericTypeParams, typedefMap, blockTypedefMap);
            if (mappedKey == null || mappedVal == null)
                return null; // Fall back to plain NSDictionary
            return $"NSDictionary<{mappedKey}, {mappedVal}>";
        }

        // NSSet<T> / NSMutableSet<T> / NSOrderedSet<T> / NSMutableOrderedSet<T> → NSSet<T>
        // Same INativeObject constraint as NSDictionary.
        if (typeRef.Name is "NSSet" or "NSMutableSet" or "NSOrderedSet" or "NSMutableOrderedSet"
            && typeRef.GenericArgs.Count == 1)
        {
            var elemArg = typeRef.GenericArgs[0];
            if (genericTypeParams != null && genericTypeParams.Contains(elemArg.Name))
                return null;
            var mappedElem = MapNativeObjectGenericArg(elemArg, declaringClassName, genericTypeParams, typedefMap, blockTypedefMap);
            if (mappedElem == null)
                return null; // Fall back to plain NSSet
            return $"NSSet<{mappedElem}>";
        }

        return null;
    }

    /// <summary>
    /// Maps an ObjC generic arg for NSDictionary/NSSet, ensuring the result implements INativeObject.
    /// Returns null if the type can't be used as a generic arg (e.g., typedefs to NSString, primitives).
    /// Unlike <see cref="MapType"/>, this does NOT convert NSString→string or other INativeObject-incompatible mappings.
    /// </summary>
    private static string? MapNativeObjectGenericArg(ObjCTypeRef typeRef, string? declaringClassName, HashSet<string>? genericTypeParams, Dictionary<string, ObjCTypeRef>? typedefMap, Dictionary<string, ObjCTypeRef>? blockTypedefMap)
    {
        var name = typeRef.Name;

        // Resolve typedefs — if it's a typedef for NSString,
        // use NSString instead of the typedef name (which won't exist as a C# type).
        if (typedefMap != null && typedefMap.TryGetValue(name, out var resolved))
        {
            // Follow the typedef chain to the underlying type
            var underlying = resolved;
            var visited = new HashSet<string> { name };
            while (typedefMap.TryGetValue(underlying.Name, out var deeper) && visited.Add(underlying.Name))
                underlying = deeper;
            name = underlying.Name;
        }

        // Known NS object types that implement INativeObject
        if (AppleFrameworkRegistry.TryMapObjCPointerType(name, out var mapped))
        {
            // string doesn't implement INativeObject — keep NSString
            if (mapped == "string")
                return "NSString";
            return mapped;
        }

        // If it's "id" (any object), use NSObject
        if (name == "id")
            return "NSObject";

        // Primitive types (int, bool, etc.) can't be used as NSDictionary generic args
        if (AppleFrameworkRegistry.IsObjCPrimitiveType(name))
            return null;

        // Unknown pointer types: module-local ObjC classes (e.g., GIDClaim) are emitted as
        // partial interfaces by bgen, which don't implement INativeObject at compile time.
        // Only use known Apple SDK types as generic args; for everything else, fall back to
        // the untyped container.
        return null;
    }
}
