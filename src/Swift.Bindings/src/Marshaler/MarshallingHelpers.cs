// Copyright (c) Microsoft Corporation.
// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

namespace BindingsGeneration
{
    public static class MarshallingHelpers
    {
        private static readonly SwiftTypeName SwiftStringTypeName = SwiftTypeName.FromModuleQualifiedName("Swift.String");
        private static readonly SwiftTypeName SwiftArrayTypeName = SwiftTypeName.FromModuleQualifiedName("Swift.Array");
        private static readonly SwiftTypeName SwiftDictionaryTypeName = SwiftTypeName.FromModuleQualifiedName("Swift.Dictionary");
        private static readonly SwiftTypeName SwiftSetTypeName = SwiftTypeName.FromModuleQualifiedName("Swift.Set");
        private static readonly SwiftTypeName SwiftOptionalTypeName = SwiftTypeName.FromModuleQualifiedName("Swift.Optional");
        private static readonly SwiftTypeName SwiftResultTypeName = SwiftTypeName.FromModuleQualifiedName("Swift.Result");

        /// <summary>
        /// Determines whether the specified type spec represents a type that can be
        /// automatically converted to/from an idiomatic .NET type (String, Array, Dictionary, or Optional).
        /// </summary>
        public static bool IsConvertibleType(TypeSpec? typeSpec)
        {
            return IsSwiftString(typeSpec) ||
                   IsLocalizedStringResource(typeSpec) ||
                   IsSwiftArray(typeSpec) ||
                   IsSwiftDictionary(typeSpec) ||
                   IsSwiftSet(typeSpec) ||
                   IsSwiftOptional(typeSpec) ||
                   IsFoundationDate(typeSpec);
        }

        /// <summary>
        /// Checks whether the type spec represents Foundation.Date.
        /// Date needs conversion: Swift Date = Double (8 bytes), C# DateTimeOffset = 12 bytes.
        /// The type database maps Date → double (matching ABI). DateProjection handles
        /// the double ↔ DateTimeOffset conversion in method bodies and property accessors.
        /// </summary>
        public static bool IsFoundationDate(TypeSpec? typeSpec)
        {
            return typeSpec is NamedTypeSpec named && named.Name == "Foundation.Date";
        }

        /// <summary>
        /// Checks whether a type spec is a <see cref="NamedTypeSpec"/> with a module
        /// and matches the given <paramref name="expectedName"/>.
        /// </summary>
        private static bool MatchesSwiftTypeName(TypeSpec? typeSpec, SwiftTypeName expectedName)
        {
            if (typeSpec is not NamedTypeSpec namedTypeSpec)
                return false;
            if (!namedTypeSpec.HasModule())
                return false;
            return SwiftTypeName.FromTypeSpec(namedTypeSpec).Equals(expectedName);
        }

        /// <summary>
        /// Determines whether the specified type spec represents Swift.String.
        /// </summary>
        public static bool IsSwiftString(TypeSpec? typeSpec) => MatchesSwiftTypeName(typeSpec, SwiftStringTypeName);

        /// <summary>
        /// Checks whether the type spec represents <c>Foundation.LocalizedStringResource</c>
        /// (iOS 16+). Its public ABI is a String wrapper, so on the simple concrete @_cdecl
        /// wire path it is projected to a C# <c>string</c> via <see cref="StringProjection"/>:
        /// the wire format is identical to a Swift.String, and the wrapper body converts with
        /// <c>LocalizedStringResource(stringLiteral:)</c> (param) / <c>String(localized:)</c>
        /// (return). The type is not yet present in the .NET Foundation assembly, so any
        /// non-scalar use (container/closure/protocol position) stays dropped — see the
        /// <c>allowProjectableScalar</c> carve-out in
        /// <see cref="ValidationRuleSet.ClassifyUnsupportedReference"/>.
        /// </summary>
        public static bool IsLocalizedStringResource(TypeSpec? typeSpec)
            => typeSpec is NamedTypeSpec named && named.Name == "Foundation.LocalizedStringResource";

        /// <summary>
        /// Whether a method/constructor is on the simple concrete @_cdecl wire path that can
        /// carry a carved-out scalar <c>LocalizedStringResource</c> as a string. Async,
        /// method-generic, and generic-parent members route to specialized emitters that do
        /// not know the LSR ↔ string conversion, so they must NOT receive the carve-out (the
        /// member is dropped with an accurate net-unavailable reason instead).
        /// </summary>
        public static bool AllowsProjectableScalarCarveOut(MethodDecl method)
            => !method.IsAsync
               && !method.IsGeneric
               && !HasGenericParent(method.ParentDecl);

        /// <summary>
        /// Property counterpart of <see cref="AllowsProjectableScalarCarveOut(MethodDecl)"/>.
        /// Async properties are re-emitted as methods upstream (so a PropertyDecl reaching the
        /// gate is synchronous); generic-parent properties route through the
        /// constrained-extension/specialization paths that do not know the LSR ↔ string conversion.
        /// </summary>
        public static bool AllowsProjectableScalarCarveOut(PropertyDecl property)
            => !HasGenericParent(property.ParentDecl);

        private static bool HasGenericParent(BaseDecl? parentDecl)
            => parentDecl is TypeDecl typeDecl && typeDecl.GenericParameters.Count > 0;

        /// <summary>
        /// Whether a by-value SwiftString parameter should be decomposed into two nint words for @_cdecl
        /// constructor/method wrappers. The @_cdecl Swift wrappers receive String as two Int words
        /// (_sW0_, _sW1_), so the C# P/Invoke must emit matching nint pairs instead of a Buffer struct.
        /// Invariant: SwiftString.Buffer is exactly 16 bytes (two nint-sized words).
        /// A carved-out scalar <see cref="IsLocalizedStringResource"/> param marshals as a string
        /// (StringProjection) and the @_cdecl wrapper reconstructs the resource from the same two
        /// Int words, so it decomposes identically.
        /// An inout String uses one address into initialized owning storage, never two words.
        /// Argument direction is authoritative; a TypeSpec's direction annotation is not.
        /// </summary>
        public static bool ShouldDecomposeStringForCdecl(MethodDecl methodDecl, ArgumentDecl argument)
            => (methodDecl.UsesCdeclConstructorWrapper || methodDecl.UsesCdeclMethodWrapper)
                && ((IsSwiftString(argument.SwiftTypeSpec) && !argument.IsInOut)
                    || IsLocalizedStringResource(argument.SwiftTypeSpec));

        /// <summary>
        /// Checks whether the type spec represents Foundation.Data.
        /// </summary>
        public static bool IsFoundationData(TypeSpec? typeSpec)
        {
            return typeSpec is NamedTypeSpec named && named.Name == "Foundation.Data";
        }

        /// <summary>
        /// Whether a Foundation.Data parameter should be decomposed into two nint words for @_cdecl
        /// constructor/method wrappers. The @_cdecl Swift wrappers receive Data as two Int words
        /// (_dW0_, _dW1_; see <see cref="CdeclParamMapper"/>), so the C# P/Invoke must emit a matching
        /// nint pair instead of passing the 16-byte Swift.Foundation.Data struct by value. Without
        /// this, on AArch64 a Data composite that lands after 7 leading integer args is split between
        /// the last GP register and the stack while the Swift side reads two whole-register Ints — the
        /// second word is lost. Mirrors <see cref="ShouldDecomposeStringForCdecl"/>.
        /// Invariant: Swift.Foundation.Data is exactly 16 bytes (two nint-sized words).
        ///
        /// Property/subscript (cdecl-property) wrappers are deliberately excluded: a setter's Data
        /// value is always at argument slot 0 or 1 (after at most a single self/inout pointer), so it
        /// never lands beyond x7. There "one 16-byte struct in x1:x2" and "two Int words in x1,x2" are
        /// ABI-identical, so passing the struct by value (the accessor path) matches the Swift side's
        /// two-word reconstruction without a register-straddle hazard. The constructor/method wrappers
        /// are the only paths where a Data composite can be pushed past x7 by leading scalar args.
        /// </summary>
        public static bool ShouldDecomposeDataForCdecl(MethodDecl methodDecl, TypeSpec? typeSpec)
            => (methodDecl.UsesCdeclConstructorWrapper || methodDecl.UsesCdeclMethodWrapper)
                && IsFoundationData(typeSpec);

        /// <summary>
        /// Determines whether the specified type spec represents Swift.Array.
        /// </summary>
        public static bool IsSwiftArray(TypeSpec? typeSpec) => MatchesSwiftTypeName(typeSpec, SwiftArrayTypeName);

        /// <summary>
        /// Determines whether the specified type spec represents Swift.Dictionary.
        /// </summary>
        public static bool IsSwiftDictionary(TypeSpec? typeSpec) => MatchesSwiftTypeName(typeSpec, SwiftDictionaryTypeName);

        /// <summary>
        /// Determines whether the specified type spec represents Swift.Set.
        /// </summary>
        public static bool IsSwiftSet(TypeSpec? typeSpec) => MatchesSwiftTypeName(typeSpec, SwiftSetTypeName);

        /// <summary>
        /// Determines whether the specified type spec represents Swift.Optional.
        /// </summary>
        public static bool IsSwiftOptional(TypeSpec? typeSpec) => MatchesSwiftTypeName(typeSpec, SwiftOptionalTypeName);

        /// <summary>
        /// Determines whether the specified type spec represents Swift.Result&lt;Success, Failure&gt;.
        /// </summary>
        public static bool IsSwiftResult(TypeSpec? typeSpec) => MatchesSwiftTypeName(typeSpec, SwiftResultTypeName);

        /// <summary>
        /// Determines whether the specified type spec represents the read-only Swift.UnsafeRawBufferPointer.
        /// Marshalled via splitting into (pointer, length) at the @_cdecl C ABI boundary,
        /// bridged to ReadOnlySpan&lt;byte&gt; on the C# side.
        /// </summary>
        public static bool IsUnsafeRawBufferPointer(TypeSpec? typeSpec)
        {
            return typeSpec is NamedTypeSpec named && named.Name == "Swift.UnsafeRawBufferPointer";
        }

        /// <summary>
        /// Determines whether the specified type spec represents the writable Swift.UnsafeMutableRawBufferPointer.
        /// Marshalled identically to <see cref="IsUnsafeRawBufferPointer"/> at the C ABI boundary
        /// (split into IntPtr pointer + nint length); the C# side exposes Span&lt;byte&gt; instead of
        /// ReadOnlySpan&lt;byte&gt; so callers can observe Swift-side mutations after the synchronous call.
        /// The read-only/mutable distinction lives only on the Swift wrapper side.
        /// </summary>
        public static bool IsUnsafeMutableRawBufferPointer(TypeSpec? typeSpec)
        {
            return typeSpec is NamedTypeSpec named && named.Name == "Swift.UnsafeMutableRawBufferPointer";
        }

        /// <summary>
        /// Determines whether the specified type spec represents either the read-only
        /// Swift.UnsafeRawBufferPointer or the writable Swift.UnsafeMutableRawBufferPointer.
        /// Both share the same (IntPtr pointer, nint length) C ABI; differences live in the
        /// public C# parameter type (ReadOnlySpan vs Span) and the Swift-side reconstruction
        /// (UnsafeRawBufferPointer vs UnsafeMutableRawBufferPointer).
        /// </summary>
        public static bool IsAnyUnsafeRawBufferPointer(TypeSpec? typeSpec)
        {
            return IsUnsafeRawBufferPointer(typeSpec) || IsUnsafeMutableRawBufferPointer(typeSpec);
        }

        /// <summary>
        /// Determines whether the specified type spec is a typed buffer pointer,
        /// Swift.UnsafeBufferPointer&lt;T&gt; or Swift.UnsafeMutableBufferPointer&lt;T&gt;. Both are a
        /// two-word value (optional base address, count) that the runtime mirrors field for field,
        /// so a @_cdecl wrapper receives the address of a copy and reads the value through it.
        /// </summary>
        public static bool IsTypedBufferPointer(TypeSpec? typeSpec)
        {
            return typeSpec is NamedTypeSpec { Name: "Swift.UnsafeBufferPointer" or "Swift.UnsafeMutableBufferPointer" };
        }

        /// <summary>
        /// Determines whether the specified type spec represents Swift.Optional wrapping
        /// an ObjC bridged type (e.g., Optional&lt;UIImage&gt;, Optional&lt;NSUrlResponse&gt;).
        /// ObjC optionals use nullable pointer ABI (nil = IntPtr.Zero), not SwiftOptional layout.
        /// </summary>
        public static bool IsOptionalObjCBridged(TypeSpec? typeSpec, ITypeDatabase typeDatabase)
        {
            if (!IsSwiftOptional(typeSpec))
                return false;
            var namedType = (NamedTypeSpec)typeSpec!;
            if (namedType.GenericParameters.Count != 1)
                return false;
            var inner = namedType.GenericParameters[0];
            if (inner is not NamedTypeSpec innerNamed || !innerNamed.HasModule())
                return false;
            var innerTypeName = SwiftTypeName.FromModuleQualifiedName(innerNamed.Name);
            if (typeDatabase.TryGetTypeRecord(innerTypeName, out var typeRecord))
                return IsObjCBridged(typeRecord) || IsObjCBridgeable(typeRecord);
            // Fallback: Apple framework ObjC classes (e.g., QuartzCore.CALayer) not in the module
            // database. Shares the exact four-clause heuristic core with TypeProjectionFactory's
            // Optional<T> / collection-element ObjC fallbacks via IsObjCPrefixBridgeCandidate, so
            // the two readers can no longer drift (the parity constraints.md demands).
            return IsObjCPrefixBridgeCandidate(innerNamed);
        }

        /// <summary>
        /// True when an <c>Optional&lt;T&gt;</c>'s inner is an Apple NS_STRING_ENUM / NS_TYPED_ENUM —
        /// a type that bridges as an <c>NSString</c> constant but whose .NET projection is a C# enum.
        /// <para>
        /// This is a NARROWING companion to <see cref="IsOptionalObjCBridged"/>, never a replacement:
        /// that predicate must keep answering the same question as <c>TypeProjectionFactory</c>, which
        /// does project this shape as an <c>OptionalProjection</c> over an
        /// <c>ObjCBridgeableProjection</c>. Call sites that bypass the projection to extract a
        /// <c>Handle</c> directly must exclude this shape — a C# enum has no <c>Handle</c> and, being a
        /// value type, no <c>?.</c> to apply — and let the adapter-aware projection convert instead.
        /// </para>
        /// </summary>
        public static bool IsOptionalAppleTypedEnum(TypeSpec? typeSpec, ITypeDatabase typeDatabase)
        {
            if (!IsSwiftOptional(typeSpec))
                return false;
            var namedType = (NamedTypeSpec)typeSpec!;
            if (namedType.GenericParameters.Count != 1)
                return false;
            if (namedType.GenericParameters[0] is not NamedTypeSpec innerNamed || !innerNamed.HasModule())
                return false;
            return typeDatabase.TryGetTypeRecord(SwiftTypeName.FromModuleQualifiedName(innerNamed.Name), out var record)
                   && record.Flags.HasFlag(TypeRecordFlags.AppleTypedEnum);
        }

        /// <summary>
        /// The ObjC-prefix bridging heuristic core: an Apple-framework reference type that has NO
        /// database record but is recognized as an ObjC class purely by its owning module and a
        /// 2–3 letter uppercase class-name prefix (UI/NS/CA/SK/…). This is the single source of
        /// truth for the four-clause heuristic shared by <see cref="IsOptionalObjCBridged"/> and
        /// <c>TypeProjectionFactory</c>'s Optional&lt;T&gt; inner and collection-element ObjC
        /// fallbacks; extracting it makes their long-standing "must stay in sync" parity structural
        /// rather than copy-paste. The value-type guard is load-bearing: an ObjC prefix alone does
        /// not prove a class (e.g. <c>PassKit.PKPaymentNetwork</c> is a value type with a PK
        /// prefix), and bridging a value type here would emit the wrong ARC shape. Clause order is
        /// immaterial — every clause is a side-effect-free registry/set lookup.
        /// </summary>
        public static bool IsObjCPrefixBridgeCandidate(NamedTypeSpec named)
        {
            ArgumentNullException.ThrowIfNull(named);
            return AppleFrameworkRegistry.IsOptionalFallbackModule(named.Module) &&
                !AppleFrameworkRegistry.IsNestedType(named.Name) &&
                !TypeDatabaseExtensions.IsKnownAppleValueType(named) &&
                AppleFrameworkRegistry.HasObjCClassPrefix(named.Name);
        }

        public static bool MethodRequiresIndirectResult(MethodEnvironment env)
        {
            if (env.MethodDecl.IsAsync) return false;

            if (IsCdeclNonSetterWrapper(env))
            {
                var cdeclResult = IsCdeclIndirectResultRequired(env);
                if (cdeclResult.HasValue) return cdeclResult.Value;
            }

            var ctorResult = IsConstructorIndirectResultRequired(env);
            if (ctorResult.HasValue) return ctorResult.Value;

            return IsTypeInherentlyIndirect(env);
        }

        /// <summary>
        /// Returns true if the method uses a @_cdecl wrapper and is NOT a setter.
        /// This guard condition appears repeatedly in indirect-result logic because
        /// setters return void and never need indirect result handling.
        /// </summary>
        internal static bool IsCdeclNonSetterWrapper(MethodEnvironment env)
        {
            return (env.MethodDecl.UsesCdeclPropertyWrapper || env.MethodDecl.UsesCdeclMethodWrapper)
                && !MethodIsSetter(env.MethodDecl);
        }

        /// <summary>
        /// Does an Optional return on the @_cdecl arm have to travel through the resultPtr buffer?
        /// Only two Optional shapes lower to a single nullable pointer the wrapper can return by
        /// value: Optional&lt;reference&gt; (a class or ObjC object) and Optional&lt;ObjC-bridgeable
        /// container&gt; such as <c>[URL]?</c>, which is handed over as a retained NSArray. Everything
        /// else is wider than a register and needs the buffer.
        ///
        /// This is the C#-side twin of the Swift-side <c>CdeclReturnMapping.Classify</c> decision, and
        /// both indirect-result deciders route through it. Restating the rule at each site is how the
        /// two drifted apart before: the general fallback omitted the bridgeable-container arm, so a
        /// <c>[URL]?</c> getter emitted a resultPtr P/Invoke against a pointer-returning wrapper.
        ///
        /// <c>BoundGenericsHandler.IsLargeOptionalParam</c> and
        /// <c>OptionalMarshalClassifier.Classify</c> answer from the same bridge-aware transport
        /// predicate. Keeping all three decisions aligned prevents the P/Invoke from taking an
        /// out-buffer path against a pointer-returning wrapper.
        /// </summary>
        internal static bool CdeclOptionalReturnNeedsIndirectResult(TypeSpec returnSpec, ITypeDatabase typeDatabase)
            => MethodWrapperEmitter.IsOptionalType(returnSpec)
                && !ExistentialHandler.IsOptionalAnyErrorSpec(returnSpec)
                && !CdeclParamMapper.IsOptionalWithReferenceInner(returnSpec, typeDatabase)
                && !IsOptionalDynamicSelf(returnSpec)
                && !CdeclParamMapper.IsOptionalObjCBridgeableContainer(returnSpec, typeDatabase);

        /// <summary>
        /// Is <paramref name="typeSpec"/> <c>Self?</c>? The wrapper returns it as a nullable class
        /// pointer (<c>CdeclReturnMapping.Classify</c>), and only a class member gets a wrapper for
        /// it. The reference test above cannot see that, because <c>Self</c> resolves to no type
        /// record of its own.
        /// </summary>
        internal static bool IsOptionalDynamicSelf(TypeSpec? typeSpec)
            => typeSpec is NamedTypeSpec { Name: "Swift.Optional", GenericParameters.Count: 1 } optional
                && optional.GenericParameters[0].IsDynamicSelf;

        /// <summary>
        /// Determines indirect result requirements specific to @_cdecl wrappers.
        /// Checks String, existential, Optional&lt;value&gt;, closure, DynamicSelf, and tuple returns.
        /// Returns null if no @_cdecl-specific decision applies (fall through to general logic).
        /// </summary>
        internal static bool? IsCdeclIndirectResultRequired(MethodEnvironment env)
        {
            var returnTypeForCdecl = env.MethodDecl.CSSignature.First();

            // Void returns never need indirect result
            if (returnTypeForCdecl.SwiftTypeSpec.IsEmptyTuple)
                return false;

            // String and the LocalizedStringResource carve-out both return their UTF-8 bytes via
            // the resultPtr out-parameter (SBW_Utf8Slice) — @_cdecl can't return a Swift struct.
            if (returnTypeForCdecl.SwiftTypeSpec is NamedTypeSpec nts &&
                (nts.Name == "Swift.String" || IsLocalizedStringResource(nts)))
                return true;

            // @objc protocol existential returns (any P / (any P)?): a single 8-byte object pointer,
            // returned BY VALUE via the ClassPointer / OptionalClassPointer convention — NOT through an
            // indirect result buffer. Decided before the generic existential arms below, which would
            // otherwise force the 40-byte opaque-container indirect path. (Checked here, ahead of the
            // generic existential branches that follow.)
            if (ExistentialHandler.IsObjCProtocolExistentialSpec(returnTypeForCdecl.SwiftTypeSpec, env.TypeDatabase))
                return false;

            // Unlike every ordinary optional existential, Optional<any Error> is one nullable
            // error-box pointer and the cdecl wrapper transfers it directly at +1.
            if (ExistentialHandler.IsOptionalAnyErrorSpec(returnTypeForCdecl.SwiftTypeSpec))
                return false;

            // Existential returns: @_cdecl can't return existential containers directly.
            if (env.ExistentialHandler.IsExistential(returnTypeForCdecl.SwiftTypeSpec))
                return true;

            // Optional<existential> returns: too large (40+ bytes) for register return.
            if (env.ExistentialHandler.IsOptionalExistential(returnTypeForCdecl.SwiftTypeSpec))
                return true;

            // Optional<value-type>: @_cdecl can't return generics directly.
            if (CdeclOptionalReturnNeedsIndirectResult(returnTypeForCdecl.SwiftTypeSpec, env.TypeDatabase))
                return true;

            // Closure returns: @_cdecl can't return closures directly — write to resultPtr buffer.
            if (returnTypeForCdecl.SwiftTypeSpec is ClosureTypeSpec)
                return true;

            // Bound generic returns requiring marshalling: @_cdecl can't return generics directly.
            // Swift wrapper writes to resultPtr via initializeMemory(as:).
            // Exceptions: Optional (handled above), ObjC-bridgeable containers (retained pointer),
            // bound-generic CLASS returns (use ClassPointer convention — retained AnyObject pointer
            // returned by value; matches CdeclReturnMapping.Classify's typeRecord.Kind == Class branch).
            if (env.BoundGenericsHandler.IsBoundGeneric(returnTypeForCdecl) &&
                env.BoundGenericsHandler.RequiresBoundGenericMarshalling(returnTypeForCdecl) &&
                !MethodWrapperEmitter.IsOptionalType(returnTypeForCdecl.SwiftTypeSpec) &&
                !CdeclParamMapper.IsObjCBridgeableContainer(returnTypeForCdecl.SwiftTypeSpec, env.TypeDatabase) &&
                !IsBoundGenericClassReturn(returnTypeForCdecl.SwiftTypeSpec, env.TypeDatabase))
                return true;

            // DynamicSelf (Self): @_cdecl wrapper returns retained class pointer directly.
            if (returnTypeForCdecl.SwiftTypeSpec.IsDynamicSelf)
                return false;

            // Tuple returns: @_cdecl wrapper writes result to resultPtr buffer.
            if (returnTypeForCdecl.SwiftTypeSpec is TupleTypeSpec ts && !ts.IsEmptyTuple)
                return true;

            return null; // No @_cdecl-specific decision — fall through
        }

        /// <summary>
        /// Returns true when the bound-generic type's parent generic (the unbound type) is a
        /// Swift class in the database. Bound-generic class returns use the ClassPointer
        /// convention — the @_cdecl wrapper returns the retained AnyObject pointer by value
        /// as UnsafeMutableRawPointer; the C# P/Invoke must receive IntPtr directly, NOT via
        /// indirect resultPtr buffer. Mirrors CdeclReturnMapping.Classify's class branch.
        /// </summary>
        internal static bool IsBoundGenericClassReturn(TypeSpec typeSpec, ITypeDatabase typeDatabase)
        {
            if (typeSpec is not NamedTypeSpec namedTypeSpec)
                return false;
            var swiftTypeName = SwiftTypeName.FromTypeSpec(namedTypeSpec);
            return typeDatabase.TryGetTypeRecord(swiftTypeName, out var record) &&
                   record.Kind == TypeRecordKind.Class;
        }

        /// <summary>
        /// Is <paramref name="typeSpec"/> the dynamic <c>Self</c> of a class member? That <c>Self</c>
        /// is the dynamic type of a class instance, so it lowers to one class reference: Swift
        /// returns it directly in the first return register (x0 / rax) at +1, never through an
        /// indirect result, whether the callee is the library's own entry point, a dispatch thunk
        /// or a Swift-convention shim the generator emits. The parent is a class when it is
        /// declared as one or when the type database records it as one, which also covers a class
        /// reached through an extension of a type declared in another module.
        /// </summary>
        internal static bool IsClassDynamicSelf(TypeSpec? typeSpec, BaseDecl? parentDecl, ITypeDatabase typeDatabase)
        {
            if (typeSpec is null || !typeSpec.IsDynamicSelf)
                return false;
            if (parentDecl is ClassDecl)
                return true;
            return parentDecl is TypeDecl parentType
                && parentType is not ProtocolDecl
                && typeDatabase.TryGetTypeRecord(parentType.SwiftTypeName, out var record)
                && record.Kind == TypeRecordKind.Class;
        }

        /// <summary>
        /// Is <paramref name="typeSpec"/> a generic parameter of the member's signature that is bound
        /// to classes: constrained to <c>AnyObject</c>, to a superclass, or to a protocol that is
        /// class-bound (declared <c>: AnyObject</c>, refining one that is, <c>@objc</c>, or a Swift-only
        /// Apple protocol <see cref="AppleFrameworkRegistry.IsKnownClassBoundProtocol"/> names). Such a
        /// parameter is one reference in Swift's lowering, which Swift passes and returns directly,
        /// whereas an unconstrained one is address-only.
        /// </summary>
        internal static bool IsClassBoundGenericParameter(MethodEnvironment env, TypeSpec? typeSpec)
        {
            if (typeSpec is not NamedTypeSpec { GenericParameters.Count: 0 } named
                || !TypeSpecHelpers.IsGenericTypeParameter(named.Name))
                return false;
            var parameter = env.MethodDecl.GenericParameters.FirstOrDefault(g => g.TypeName == named.Name)
                ?? (env.ParentDecl as TypeDecl)?.GenericParameters.FirstOrDefault(g => g.TypeName == named.Name);
            if (parameter is null)
                return false;
            foreach (var conformance in parameter.GenericConformances)
            {
                var target = conformance.ConformanceTarget;
                if (target.ModuleQualifiedName is "AnyObject" or "Swift.AnyObject")
                    return true;
                if (AppleFrameworkRegistry.IsKnownClassBoundProtocol(target.ModuleQualifiedName))
                    return true;
                if (!env.TypeDatabase.TryGetTypeRecord(target, out var record))
                    continue;
                if (record.Kind == TypeRecordKind.Class)
                    return true;
                if (record.Kind == TypeRecordKind.Protocol
                    && (record.Flags & (TypeRecordFlags.ClassBound | TypeRecordFlags.ObjCBridged)) != 0)
                    return true;
            }
            // `AnyObject` is a layout constraint, which the parsed conformances leave out; the
            // member's signature keeps it, and the parent's when the type declares it.
            return SignatureRequiresClass(env.MethodDecl.ParsedGenericSignature, parameter)
                || (env.ParentDecl is TypeDecl parentType && SignatureRequiresClass(parentType.ParsedTypeGenericSignature, parameter));
        }

        /// <summary>
        /// Does <paramref name="signature"/> require <paramref name="parameter"/> itself to be a class
        /// (<c>AnyObject</c>)? A signature names the parameter by its raw token, or in the sugared
        /// dialect by its declared name.
        /// </summary>
        internal static bool SignatureRequiresClass(GenericSignatureModel signature, GenericArgumentDecl parameter)
            => signature.Requirements.Any(r => r.IsDirect && r.Kind == GenericRequirementKind.Conformance
                && (r.SubjectRoot == parameter.TypeName || r.SubjectRoot == parameter.SugaredTypeName)
                && r.Target is "AnyObject" or "Swift.AnyObject");

        /// <summary>
        /// Is <paramref name="typeSpec"/> <c>Optional</c> of a class-bound generic parameter? Its
        /// layout is one nullable pointer (nil is null), which a Swift-convention call passes and
        /// returns directly, unlike the Optional of an address-only generic parameter.
        /// </summary>
        internal static bool IsOptionalOfClassBoundGenericParameter(MethodEnvironment env, TypeSpec? typeSpec)
            => typeSpec is NamedTypeSpec { Name: "Swift.Optional", GenericParameters.Count: 1 } optional
                && IsClassBoundGenericParameter(env, optional.GenericParameters[0]);

        /// <summary>
        /// Does this argument cross a Swift-convention call (a direct import, a bridge or a native
        /// thunk, not a <c>@_cdecl</c> wrapper) as a class-bound generic parameter, passed by value?
        /// Swift reads it as the reference itself. The body still marshals it into a buffer, which
        /// keeps its ownership (a consumed argument is handed over, a borrowed one destroyed after
        /// the call), and passes the reference the buffer holds instead of the buffer's address.
        /// </summary>
        internal static bool PassesGenericAsSwiftReference(MethodEnvironment env, ArgumentDecl argument)
            => argument.IsGeneric && !argument.IsInOut
                && !env.MethodDecl.IsAsync && !env.MethodDecl.UsesCdeclWrapper
                && IsClassBoundGenericParameter(env, argument.SwiftTypeSpec);

        /// <summary>
        /// Does this member return a class-bound generic parameter, or the Optional of one, across a
        /// Swift-convention call? Swift returns the (nullable) reference directly in the first return
        /// register, with no indirect result. The body still allocates the result buffer the generic return reads from and
        /// stores the returned reference into it, so ownership is handled as for any generic result.
        /// </summary>
        internal static bool ReturnsGenericAsSwiftReference(MethodEnvironment env)
        {
            if (env.MethodDecl.IsAsync || env.MethodDecl.UsesCdeclWrapper || env.MethodDecl.IsConstructor)
                return false;
            var returnArgument = env.MethodDecl.CSSignature.FirstOrDefault();
            if (returnArgument is null)
                return false;
            return (returnArgument.IsGeneric && IsClassBoundGenericParameter(env, returnArgument.SwiftTypeSpec))
                || (!env.MethodDecl.HasOptionalPointerWrapper && !env.MethodDecl.UsesWrapperLibrary
                    && IsOptionalOfClassBoundGenericParameter(env, returnArgument.SwiftTypeSpec));
        }

        /// <summary>
        /// Is <paramref name="typeSpec"/> an Optional of one native Swift class reference: the
        /// <c>Self</c> of a class member, or a Swift class that is not ObjC-bridged? Such an
        /// Optional is a single pointer with nil as null, and Swift returns it directly in the
        /// first return register (x0 / rax) at +1, exactly like the bare reference. Every other
        /// Optional payload carries a tag or a spare inhabitant instead.
        /// </summary>
        internal static bool IsOptionalSwiftClassReference(TypeSpec? typeSpec, BaseDecl? parentDecl, ITypeDatabase typeDatabase)
        {
            if (typeSpec is not NamedTypeSpec { Name: "Swift.Optional", GenericParameters.Count: 1 } optional)
                return false;
            var inner = optional.GenericParameters[0];
            if (inner.IsDynamicSelf)
                return IsClassDynamicSelf(inner, parentDecl, typeDatabase);
            return inner is NamedTypeSpec innerNamed
                && innerNamed.HasModule()
                && typeDatabase.TryGetTypeRecord(SwiftTypeName.FromTypeSpec(innerNamed), out var record)
                && record.Kind == TypeRecordKind.Class
                && !IsObjCBridged(record);
        }

        /// <summary>
        /// Determines indirect result requirements for constructors.
        /// Failable constructors and non-frozen struct constructors need indirect result.
        /// Returns null if the method is not a constructor or no constructor-specific rule applies.
        /// </summary>
        internal static bool? IsConstructorIndirectResultRequired(MethodEnvironment env)
        {
            if (!env.MethodDecl.IsConstructor) return null;

            // Failable constructors (init?) normally need indirect result because they return
            // Optional<Self> which must be checked for None before extracting the value.
            //
            // Exception: a CLASS routed through a @_cdecl wrapper. The Swift wrapper returns a
            // nullable retained class pointer (UnsafeMutableRawPointer?) DIRECTLY — nil maps to a
            // null pointer — exactly like a non-failable class constructor. The Swift side proves
            // this independently: CdeclSignatureContract emits no ResultPtr phase for a class
            // constructor (needsResultPtr = !isClass). So the C# P/Invoke must also return the
            // pointer directly; adding a leading resultPtr here would shift every real argument one
            // slot to the right (the first scalar/pointer arg lands in the wrong Swift parameter).
            if (env.MethodDecl.IsFailable)
                return !(env.MethodDecl.UsesCdeclConstructorWrapper && env.ParentDecl is ClassDecl);

            // Non-frozen struct constructors use indirect result (struct too large for registers).
            // Class constructors return a pointer directly — NOT via indirect result.
            // Enum constructors fall through to type-based checks.
            if (env.ParentDecl is StructDecl structDecl && !structDecl.IsFrozen) return true;

            // @_cdecl constructor wrappers for structs/enums always write to resultPtr.
            // The Swift @_cdecl function signature takes UnsafeMutableRawPointer as the first
            // parameter and returns void (see CdeclSignatureContract: "Struct constructors
            // always write to result buffer"). The C# P/Invoke must match by adding an IntPtr
            // resultPtr parameter and returning void, not returning the struct by value.
            if (env.MethodDecl.UsesCdeclConstructorWrapper && env.ParentDecl is not ClassDecl)
                return true;

            return null; // Enum constructors or frozen struct constructors — fall through
        }

        /// <summary>
        /// Type-based indirect result determination for non-@_cdecl and non-constructor cases.
        /// Checks DynamicSelf, closures, existentials, tuples, bound generics, and TypeRecord-based dispatch.
        /// </summary>
        internal static bool IsTypeInherentlyIndirect(MethodEnvironment env)
        {
            var returnType = env.MethodDecl.CSSignature.First();
            bool isCdeclNonSetter = IsCdeclNonSetterWrapper(env);

            // DynamicSelf (Self return type). A class member's Self is one class reference, which
            // Swift returns directly in the first return register on every route, the generated
            // Swift-convention shims included. Elsewhere Self stays indirect.
            if (returnType.SwiftTypeSpec.IsDynamicSelf)
                return !IsClassDynamicSelf(returnType.SwiftTypeSpec, env.ParentDecl, env.TypeDatabase);

            // Self? of a class member is one nullable class reference, returned in the same
            // register with nil as null. Decided here because Self has no type record of its own:
            // the bound-generic arm below would read Self? as an optional existential and
            // force an indirect result the callee never writes.
            if (IsOptionalDynamicSelf(returnType.SwiftTypeSpec)
                && IsClassDynamicSelf(((NamedTypeSpec)returnType.SwiftTypeSpec).GenericParameters[0], env.ParentDecl, env.TypeDatabase))
                return false;

            // Closure return types: non-cdecl passes as function pointers directly.
            if (returnType.SwiftTypeSpec is ClosureTypeSpec)
                return false;

            // Existential return types (protocol types) are passed via existential containers (IntPtr).
            // The opaque existential (`Any`, markers only) is the exception on a direct
            // Swift-convention import: Swift returns it through the indirect-result register,
            // although its four-word container would fit the managed convention's registers.
            if (env.ExistentialHandler.IsExistential(returnType.SwiftTypeSpec))
                return DirectSwiftCallLowering.ReturnsOpaqueExistentialIndirectly(env);

            // Optional<existential> return types: too large for register return via CallConvSwift.
            // When the @_cdecl path didn't catch this (e.g., flag timing), force indirect result.
            if (env.ExistentialHandler.IsOptionalExistential(returnType.SwiftTypeSpec) &&
                (env.MethodDecl.UsesCdeclPropertyWrapper || env.MethodDecl.UsesCdeclMethodWrapper))
                return true;

            // Non-generic tuple return types are handled by TupleHandler, not via indirect result.
            // Tuples with generic type parameter elements require indirect result (sret).
            if (returnType.SwiftTypeSpec is TupleTypeSpec tupleSpec && !tupleSpec.IsEmptyTuple)
            {
                var tupleHandler = new TupleHandler(env.TypeDatabase);
                return tupleHandler.HasGenericTypeParameterElements(tupleSpec);
            }

            // Bound generics that require marshalling return IntPtr directly from PInvoke.
            if (!env.MethodDecl.IsConstructor &&
                env.BoundGenericsHandler.IsBoundGeneric(returnType) &&
                env.BoundGenericsHandler.RequiresBoundGenericMarshalling(returnType))
            {
                // @_cdecl Optional<value-type> or Optional<existential>: force IndirectResult.
                if (isCdeclNonSetter &&
                    CdeclOptionalReturnNeedsIndirectResult(returnType.SwiftTypeSpec, env.TypeDatabase))
                {
                    return true;
                }
                // Optional<existential> without @_cdecl flag (e.g., property accessor where
                // UsesCdeclPropertyWrapper isn't visible yet): check existential type directly.
                // Exception: Optional<any Error> is 8 bytes (boxed reference, nil = 0) and
                // returned directly in x0 — keep it on the direct-IntPtr path so the wrapper
                // body uses the returned pointer instead of a never-written sret buffer.
                // Both predicates (IsOptionalExistential + IsProtocolExistentialType) match
                // Optional<any Error>, so the AnyError exclusion has to gate the whole branch.
                if (!ExistentialHandler.IsOptionalAnyErrorSpec(returnType.SwiftTypeSpec) &&
                    (env.ExistentialHandler.IsOptionalExistential(returnType.SwiftTypeSpec) ||
                     CdeclParamMapper.IsProtocolExistentialType(returnType.SwiftTypeSpec, env.TypeDatabase)))
                {
                    return true;
                }
                // A Swift-convention call returns an address-only bound generic (Result over a
                // generic payload, a resilient generic struct) through the indirect-result
                // register, never in x0/rax. Importing it as an IntPtr return leaves the callee
                // writing through whatever that register held.
                if (!isCdeclNonSetter &&
                    SwiftLayoutResolver.IsAddressOnlyResult(returnType.SwiftTypeSpec, env.MethodDecl, env.ParentDecl as TypeDecl, env.TypeDatabase))
                {
                    return true;
                }
                return false;
            }

            if (returnType.IsGeneric) return true;

            TypeRecord typeRecord = env.TypeDatabase.GetTypeRecordOrThrow(returnType.SwiftTypeSpec);

            // @_cdecl: NSString typedef structs need indirect result.
            if (isCdeclNonSetter &&
                IsObjCBridged(typeRecord) &&
                returnType.SwiftTypeSpec is NamedTypeSpec nsTypedefSpec &&
                AppleFrameworkRegistry.TryGetNetTypeName(nsTypedefSpec.Name, out var remappedName) &&
                remappedName == "Foundation.NSString")
                return true;

            // Swift classes return pointers directly in registers
            if (typeRecord.Kind == TypeRecordKind.Class)
                return false;

            // Simple enums are C# value types returned directly in registers, except a non-frozen
            // one on a direct Swift-convention import: its layout is resilient outside its module,
            // so Swift returns it through the indirect-result register
            // (DirectSwiftCallLowering.ClassifySimpleEnum). A @_cdecl wrapper or a native thunk
            // returns every simple enum as a scalar.
            if (typeRecord.Kind == TypeRecordKind.Enum &&
                (typeRecord.Flags & TypeRecordFlags.SimpleEnum) != 0)
                return DirectSwiftCallLowering.ClassifySimpleEnumResult(env) == DirectSimpleEnumCarrier.ByAddress;

            // ObjC-bridgeable value types (e.g., URL) return as ObjC class pointers, not indirect result.
            if (IsObjCBridgeable(typeRecord))
                return false;

            if (!IsTypeFrozen(typeRecord)) return true;

            // @_cdecl: frozen structs also need indirect result (except primitives).
            if (isCdeclNonSetter &&
                !CdeclParamMapper.IsCdeclPrimitive(returnType.SwiftTypeSpec))
                return true;

            return false;
        }

        public static bool MethodRequiresSwiftSelf(MethodEnvironment env)
        {
            if (env.ParentDecl is ModuleDecl) return false; // global funcs
            if (env.MethodDecl.MethodType == MethodType.Static) return false;
            if (env.MethodDecl.IsConstructor) return false;

            return true;
        }

        /// <summary>
        /// True when the native function a class member's P/Invoke reaches takes the class's thick
        /// metatype in the self register, so the P/Invoke has to supply it.
        ///
        /// On a class, actor or ObjC-rooted Swift class, Swift lowers every metatype-receiving
        /// member as <c>@convention(method)</c> over <c>@thick Self.Type</c>: the allocating
        /// initializer (whose body calls <c>swift_allocObject</c> with the metadata taken from that
        /// register), every <c>static</c> and <c>class</c> method, property accessor and subscript
        /// accessor, and every operator (a static function). The callee reads the dynamic type, the
        /// class's generic arguments and the witness tables the class declares out of that register.
        /// A P/Invoke that leaves it undefined gets whatever the register last held: an allocation
        /// with a garbage isa that faults on release, a <c>class func</c> that dispatches on a
        /// stale type, or a generic body reading its metadata from a stray pointer.
        ///
        /// A struct or enum static has a thin metatype — no self register at all — and is not
        /// covered here. Nor is any lane where Swift source performs the call: an
        /// <c>@_cdecl</c> wrapper, native thunk, free-function wrapper or top-level bypass wrapper
        /// is a function with no self, and Swift materialises the metatype at its call. Async
        /// members reach the native code through an async-bridge free function. A Swift-convention
        /// wrapper that is itself an extension member of the class (the default-argument and
        /// debug-parameter shims, the <c>ArraySlice</c> normalisation wrapper) does read the
        /// register, so it stays covered.
        /// </summary>
        public static bool RequiresClassMetatypeSelf(MethodEnvironment env)
        {
            var methodDecl = env.MethodDecl;
            if (env.ParentDecl is not ClassDecl) return false;
            if (!methodDecl.IsConstructor && methodDecl.MethodType != MethodType.Static) return false;
            if (methodDecl.IsAsync) return false;
            if (methodDecl.IsProtocolExtensionMethod) return false;
            if (WrapperValidation.GetCallingConvention(methodDecl) != PInvokeCallingConvention.Swift) return false;
            if (methodDecl.UsesFreeFunctionWrapper || methodDecl.TargetsTopLevelFunction) return false;

            return true;
        }

        /// <summary>
        /// Where the native function a member's P/Invoke reaches finds its parent type's generic
        /// arguments and the witness tables of the conformances the parent declares on them.
        /// </summary>
        public enum ParentGenericContext
        {
            /// <summary>Each generic parameter's metadata and witness tables are arguments: every
            /// lane where Swift source makes the call (a wrapper or native thunk), and every
            /// member of a non-generic parent.</summary>
            Arguments,

            /// <summary>The class's thick metatype in the self register (<see cref="RequiresClassMetatypeSelf"/>).</summary>
            ClassMetatypeSelf,

            /// <summary>The class instance in the self register: its isa is the class's metadata.</summary>
            ClassInstanceSelf,

            /// <summary>One argument, the parent's own metadata, in the first metadata slot: the
            /// polymorphic convention of an instance member of a generic struct or enum.</summary>
            ParentMetadataArgument,
        }

        /// <summary>
        /// Classifies how the native function a member's P/Invoke reaches recovers its parent's
        /// generic context. Swift's polymorphic convention fulfils every generic requirement it
        /// can from a source it already has, and passes only the rest. A direct call to an
        /// instance member of a generic type has one: the class instance (whose isa carries the
        /// class's generic arguments and declared witness tables), or, on a struct or enum, the
        /// parent's metadata, which the callee takes in the first metadata slot and which carries
        /// the same. Swift-convention members reached through Swift source (an <c>@_cdecl</c> or
        /// method wrapper, a native thunk, a free-function wrapper) and protocol extension members
        /// take every generic argument explicitly.
        /// </summary>
        public static ParentGenericContext GetParentGenericContext(MethodEnvironment env)
        {
            if (RequiresClassMetatypeSelf(env)) return ParentGenericContext.ClassMetatypeSelf;
            var methodDecl = env.MethodDecl;
            if (methodDecl.IsConstructor || methodDecl.MethodType == MethodType.Static)
                return ParentGenericContext.Arguments;
            if (methodDecl.UsesCdeclWrapper || methodDecl.UsesCdeclMethodWrapper || methodDecl.UsesNativeThunk
                || methodDecl.UsesFreeFunctionWrapper || methodDecl.IsProtocolExtensionMethod)
                return ParentGenericContext.Arguments;
            if (env.ParentDecl is not TypeDecl { IsGeneric: true } || methodDecl.GenericParameters.Count == 0)
                return ParentGenericContext.Arguments;
            if (env.ParentDecl is ClassDecl) return ParentGenericContext.ClassInstanceSelf;
            // The parent's metadata comes from the helper class's metadata accessor.
            return env.PInvokeHelperContext is null
                ? ParentGenericContext.Arguments
                : ParentGenericContext.ParentMetadataArgument;
        }

        /// <summary>
        /// True when the native function takes no metadata argument for
        /// <paramref name="genericParameterName"/>, a generic parameter of the parent type, because
        /// <see cref="GetParentGenericContext"/> already supplies it. Under
        /// <see cref="ParentGenericContext.ParentMetadataArgument"/> the parent's first generic
        /// parameter keeps its slot, which the call fills with the parent's metadata; the others
        /// take none. A method's own generic parameter is always passed.
        /// </summary>
        public static bool IsGenericParameterMetadataFulfilledBySelf(
            MethodEnvironment env, string genericParameterName)
        {
            var context = GetParentGenericContext(env);
            if (context == ParentGenericContext.Arguments) return false;
            if (env.ParentDecl is not TypeDecl parent) return false;
            var index = parent.GenericParameters.FindIndex(p =>
                string.Equals(p.TypeName, genericParameterName, StringComparison.Ordinal));
            if (index < 0) return false;
            return context != ParentGenericContext.ParentMetadataArgument || index > 0;
        }

        /// <summary>
        /// True when the witness table for <paramref name="genericParameterName"/>'s conformance to
        /// <paramref name="protocol"/> comes from <see cref="GetParentGenericContext"/>: the parent
        /// type itself declares that conformance on that parameter, so its metadata stores the
        /// table. A conformance a constrained extension adds on top of the parent's own signature
        /// is not stored there, so the native function still takes it as an argument, as it takes
        /// every conformance of a method's own generic parameter.
        /// </summary>
        public static bool IsConformanceFulfilledBySelf(
            MethodEnvironment env, string genericParameterName, SwiftTypeName protocol)
        {
            if (GetParentGenericContext(env) == ParentGenericContext.Arguments) return false;
            if (env.ParentDecl is not TypeDecl parent) return false;
            var declared = parent.GenericParameters.FirstOrDefault(p =>
                string.Equals(p.TypeName, genericParameterName, StringComparison.Ordinal));
            if (declared is null) return false;
            return declared.GenericConformances.Any(c => string.Equals(
                c.ConformanceTarget.ModuleQualifiedName, protocol.ModuleQualifiedName, StringComparison.Ordinal));
        }

        /// <summary>
        /// True for non-cdecl sync returns of multi-element tuples where every top-level element
        /// is a bare generic type parameter. Such tuples are uniformly address-only in Swift's
        /// ABI and use split @out registers — one per element (x0, x1, …) rather than a single
        /// x8 SwiftIndirectResult register. The P/Invoke must declare N IntPtr result params,
        /// the wrapper must allocate per-element buffers, and the read site must marshal each
        /// element separately and synthesize the tuple.
        ///
        /// Mixed tuples (e.g., (T, Int) → (@out T, Int)) and tuples whose elements are bound
        /// generics returned direct (Array&lt;T&gt;, UnsafePointer&lt;T&gt;, etc.) use a different
        /// lowering and are NOT handled by this branch — see
        /// <see cref="IsUnmodeledMixedGenericTupleReturn"/>, which fails those shapes closed
        /// (member skipped) instead of letting them fall through to the single-x8
        /// SwiftIndirectResult fallback, whose register assignment does not match theirs.
        /// The narrow gate trades coverage for safety: only the fully bare-generic shape is
        /// provably uniform-@out across Swift's ABI rules.
        ///
        /// Excluded paths:
        ///   - @_cdecl wrappers (use a single resultPtr buffer the wrapper writes into).
        ///   - Native thunks (use AAPCS64 hidden x8 register for struct return buffers).
        ///   - Wrapper-library indirection (declared with explicit indirect-result shapes).
        ///   - Async methods (use callback flattening, not indirect result).
        ///   - Constructors (use _payload SafeHandle).
        ///   - Empty/single-element tuples (Swift collapses single element to bare type).
        ///   - Any tuple element that is not a bare generic type parameter.
        /// </summary>
        public static bool IsMultiElementGenericTupleIndirectReturn(MethodEnvironment env)
        {
            if (env.MethodDecl.IsConstructor) return false;
            if (env.MethodDecl.IsAsync) return false;
            if (env.MethodDecl.UsesCdeclWrapper) return false;
            if (env.MethodDecl.UsesNativeThunk) return false;
            if (env.MethodDecl.UsesWrapperLibrary) return false;

            var returnType = env.MethodDecl.CSSignature.First();
            if (returnType.SwiftTypeSpec is not TupleTypeSpec tupleSpec) return false;
            if (tupleSpec.IsEmptyTuple) return false;
            if (tupleSpec.Elements.Count < 2) return false;

            return env.TupleHandler.AllElementsAreBareGenericTypeParameter(tupleSpec);
        }

        /// <summary>
        /// True for non-cdecl sync returns of multi-element tuples that contain generic type
        /// parameters but are NOT uniformly bare (e.g. (T, Int), (Array&lt;T&gt;, T), (T, T?)).
        /// Swift lowers such a tuple result element-wise: each address-only element becomes its
        /// own leading indirect-result pointer argument (x0, x1, …) while loadable elements
        /// (Int, Array's ref, String's two words, …) return direct in result registers —
        /// verified against SIL (`(@out T, Int)`) and LLVM IR (`i64 f(ptr, …)`). Neither the
        /// single-x8 SwiftIndirectResult fallback nor the uniform multi-@out branch
        /// (<see cref="IsMultiElementGenericTupleIndirectReturn"/>) matches that register
        /// assignment, so emitting either produces a call that reads garbage or corrupts
        /// arguments. Callers must skip the member (fail closed) rather than emit.
        ///
        /// Excluded paths mirror <see cref="IsMultiElementGenericTupleIndirectReturn"/>:
        /// @_cdecl wrappers marshal the tuple through a wrapper-owned buffer, native thunks and
        /// wrapper-library shapes declare their own explicit lowering, async methods flatten
        /// results through a callback, and constructors cannot return tuples.
        /// </summary>
        public static bool IsUnmodeledMixedGenericTupleReturn(MethodEnvironment env)
        {
            if (env.MethodDecl.IsConstructor) return false;
            if (env.MethodDecl.IsAsync) return false;
            if (env.MethodDecl.UsesCdeclWrapper) return false;
            if (env.MethodDecl.UsesNativeThunk) return false;
            if (env.MethodDecl.UsesWrapperLibrary) return false;

            var returnType = env.MethodDecl.CSSignature.First();
            if (returnType.SwiftTypeSpec is not TupleTypeSpec tupleSpec) return false;
            if (tupleSpec.IsEmptyTuple) return false;
            if (tupleSpec.Elements.Count < 2) return false;

            return env.TupleHandler.HasGenericTypeParameterElements(tupleSpec) &&
                   !env.TupleHandler.AllElementsAreBareGenericTypeParameter(tupleSpec);
        }

        /// <summary>
        /// True for non-cdecl sync returns of multi-element tuples with an address-only element
        /// that no generic tuple branch models: a resilient struct or enum, an existential with an
        /// opaque buffer (<c>any P</c>, <c>Any</c>) or any other element the layout resolver says a
        /// Swift-convention call returns indirectly (<see cref="SwiftLayoutResolver.IsAddressOnlyResult"/>).
        /// Swift splits such a tuple result: each address-only element becomes its own leading
        /// indirect-result pointer argument and the loadable rest returns direct (IR:
        /// <c>(R, Int32)</c> lowers to <c>i32 f(ptr %out0, …)</c>). A direct import declares the
        /// tuple as a <c>ValueTuple</c> return instead, so the callee writes the element through an
        /// argument register the call passed something else in, and the caller reads registers the
        /// callee never set. Callers must skip the member rather than emit. The uniform all-bare
        /// generic shape keeps its own multi-@out branch, and the excluded paths mirror
        /// <see cref="IsUnmodeledMixedGenericTupleReturn"/>.
        /// </summary>
        public static bool IsUnmodeledAddressOnlyTupleReturn(MethodEnvironment env, out string offendingElement)
        {
            offendingElement = string.Empty;
            if (env.MethodDecl.IsConstructor) return false;
            if (env.MethodDecl.IsAsync) return false;
            if (env.MethodDecl.UsesCdeclWrapper) return false;
            if (env.MethodDecl.UsesNativeThunk) return false;
            if (env.MethodDecl.UsesWrapperLibrary) return false;

            var returnType = env.MethodDecl.CSSignature.First();
            if (returnType.SwiftTypeSpec is not TupleTypeSpec tupleSpec) return false;
            if (tupleSpec.IsEmptyTuple) return false;
            if (tupleSpec.Elements.Count < 2) return false;
            if (env.TupleHandler.AllElementsAreBareGenericTypeParameter(tupleSpec)) return false;

            foreach (var element in tupleSpec.Elements)
            {
                // The layout resolver cannot place a composition whose participants it only knows
                // from the type database (any P & Sendable), but the opaque container is address-only
                // whatever its participants.
                if (SwiftLayoutResolver.IsAddressOnlyResult(element, env.MethodDecl, env.ParentDecl as TypeDecl, env.TypeDatabase)
                    || WrapperEmitter.ClassifyTupleExistentialElement(element, env.ExistentialHandler, env.TypeDatabase, out _)
                        == WrapperEmitter.TupleExistentialLayout.Opaque)
                {
                    offendingElement = element.ToString(true);
                    return true;
                }
            }
            return false;
        }

        public static bool IsTypeFrozen(TypeRecord typeRecord)
        {
            return (typeRecord.Flags & TypeRecordFlags.Frozen) != 0;
        }

        public static bool RequiresMemoryManagement(TypeRecord typeRecord)
        {
            return (typeRecord.Flags & TypeRecordFlags.RequiresMemoryManagement) != 0;
        }

        public static bool IsFrozenStructProjectedAsClass(TypeRecord typeRecord)
        {
            return typeRecord.Kind == TypeRecordKind.Struct &&
                   (typeRecord.Flags & TypeRecordFlags.Frozen) != 0 &&
                   (typeRecord.Flags & TypeRecordFlags.RequiresMemoryManagement) != 0;
        }

        /// <summary>
        /// Determines if a type is an Objective-C bridged class that should be remapped
        /// to its .NET iOS binding equivalent (e.g., UIKit.UIImage instead of Swift.UIImage).
        /// </summary>
        /// <param name="typeRecord">The type record to check.</param>
        /// <returns>True if the type is ObjC bridged, false otherwise.</returns>
        public static bool IsObjCBridged(TypeRecord typeRecord)
        {
            return (typeRecord.Flags & TypeRecordFlags.ObjCBridged) != 0;
        }

        /// <summary>
        /// Checks whether a type record represents an ObjC-bridgeable value type (e.g., Foundation.URL).
        /// These Swift value types freely bridge to ObjC classes via _ObjectiveCBridgeable and cross
        /// the @_cdecl boundary as ObjC object pointers instead of Swift struct bytes.
        /// </summary>
        public static bool IsObjCBridgeable(TypeRecord typeRecord)
        {
            return (typeRecord.Flags & TypeRecordFlags.ObjCBridgeable) != 0;
        }

        /// <summary>
        /// Unwraps Optional&lt;T&gt; to get the inner type spec, recursively handling nested optionals.
        /// Returns null if the input is not a NamedTypeSpec.
        /// </summary>
        public static TypeSpec? UnwrapOptionalTypeSpec(TypeSpec typeSpec)
        {
            if (typeSpec is not NamedTypeSpec namedType)
                return null;

            var nameWithoutModule = namedType.Name.Contains('.')
                ? namedType.Name.Substring(namedType.Name.LastIndexOf('.') + 1)
                : namedType.Name;
            if (nameWithoutModule == "Optional" && namedType.GenericParameters.Count == 1)
                return UnwrapOptionalTypeSpec(namedType.GenericParameters[0]);

            return namedType;
        }

        /// <summary>
        /// Determines if a class type is rooted in an ObjC hierarchy (e.g., inherits from NSObject/CALayer).
        /// </summary>
        public static bool IsObjCRooted(TypeRecord typeRecord)
        {
            return (typeRecord.Flags & TypeRecordFlags.ObjCRooted) != 0;
        }

        /// <summary>
        /// Determines whether a type's C# projection exposes the native pointer through a bare
        /// <c>.Handle</c> accessor rather than an ISwiftObject <c>.Payload</c> SafeHandle. True for
        /// every ObjC-backed flavor: an ObjC-rooted Swift class (NSObject subclass we emit), an
        /// ObjC-bridged reference type (a .NET iOS binding around NSObject/CFType, e.g.
        /// <c>CoreGraphics.CGContext</c>, <c>UIKit.UIImage</c>), and an ObjC-bridgeable value type
        /// (e.g. <c>Foundation.URL</c> → <c>NSUrl</c>). None of these carry a <c>.Payload</c>, so a
        /// marshalling site that hardcodes <c>.Payload.DangerousGetHandle()</c> for them fails to
        /// compile. This is the single predicate emitters should consult so the ObjC-rooted vs
        /// ObjC-bridged halves can't drift apart across call sites.
        /// </summary>
        public static bool UsesHandleAccessor(TypeRecord typeRecord)
        {
            return IsObjCRooted(typeRecord) || IsObjCBridged(typeRecord) || IsObjCBridgeable(typeRecord);
        }

        /// <summary>
        /// Determines if a method is a property setter based on its name.
        /// Property setters are generated with names ending in "_Set".
        /// </summary>
        /// <param name="methodDecl">The method declaration to check.</param>
        /// <returns>True if the method is a property setter, false otherwise.</returns>
        public static bool MethodIsSetter(MethodDecl methodDecl)
        {
            return methodDecl.Name.EndsWith("_Set");
        }

        /// <summary>
        /// Maps a Swift module name to its corresponding .NET namespace.
        /// Returns the original module name if no mapping exists.
        /// All emission paths MUST use this method instead of maintaining local copies of the mapping.
        /// </summary>
        public static string MapSwiftModuleToNetNamespace(string swiftModule)
            => AppleFrameworkRegistry.MapModuleToNetNamespace(swiftModule);

        /// <summary>
        /// Maps a module-qualified Swift type name (e.g., "QuartzCore.CALayer") to its
        /// .NET equivalent (e.g., "CoreAnimation.CALayer"). If the module has no mapping,
        /// the original name is returned unchanged.
        /// </summary>
        public static string MapQualifiedTypeToNet(string qualifiedSwiftTypeName)
        {
            if (string.IsNullOrEmpty(qualifiedSwiftTypeName))
                return qualifiedSwiftTypeName;

            // Check explicit type remapping first (handles both module remapping AND type name changes)
            if (AppleFrameworkRegistry.TryGetNetTypeName(qualifiedSwiftTypeName, out var remapped))
                return remapped;

            var dotIndex = qualifiedSwiftTypeName.IndexOf('.');
            if (dotIndex <= 0)
                return qualifiedSwiftTypeName;

            var swiftModule = qualifiedSwiftTypeName.Substring(0, dotIndex);
            var typeName = qualifiedSwiftTypeName.Substring(dotIndex + 1);
            var netNamespace = MapSwiftModuleToNetNamespace(swiftModule);
            return $"{netNamespace}.{typeName}";
        }

        /// <summary>
        /// Replaces all known Swift module names with their .NET namespace equivalents
        /// within a free-form string (e.g., diagnostic messages, attribute content).
        /// Matches module names followed by a dot to avoid false positives.
        /// </summary>
        public static string MapModulesInString(string text)
            => AppleFrameworkRegistry.MapModulesInString(text);

        /// <summary>
        /// Gets the fully-qualified .NET base type name for an ObjC-rooted class.
        /// Maps the Swift module to the corresponding .NET namespace and uses the
        /// ObjC class name from the superclass chain.
        /// </summary>
        /// <param name="classDecl">The class declaration with an ObjC superclass.</param>
        /// <param name="currentModuleName">The Swift module currently being emitted. When supplied
        /// together with <paramref name="typeDatabase"/>, a bare <c>c:objc(cs)…</c> superclass is first
        /// resolved against this module's own mixed ObjC-bridge records before the ABI module segment is
        /// trusted — the ABI's <c>superclassNames</c> can mis-attribute a locally-declared ObjC helper
        /// class to an unrelated imported module.</param>
        /// <param name="typeDatabase">The type database, consulted for the same-module bridge record.</param>
        /// <returns>The .NET type name (e.g., "CoreAnimation.CALayer", "UIKit.UIControl").</returns>
        public static string? GetObjCBaseTypeName(
            ClassDecl classDecl,
            string? currentModuleName = null,
            ITypeDatabase? typeDatabase = null)
        {
            if (!classDecl.HasObjCSuperclass || classDecl.DirectSuperclassName == null)
                return null;

            var dotIdx = classDecl.DirectSuperclassName.IndexOf('.');
            if (dotIdx > 0)
            {
                var module = classDecl.DirectSuperclassName.Substring(0, dotIdx);

                // A pure ObjC class declared in THIS mixed framework's own bridging header carries no
                // module identity in its USR (bare `c:objc(cs)<Name>`), so the Swift digester attributes
                // it to some other module the framework `import`s — the ABI's `superclassNames` segment
                // is unreliable (e.g. CombineCocoa's `ObjcDelegateProxy` is reported as
                // `Runtime.ObjcDelegateProxy` because the module also imports an unrelated `Runtime`
                // package). The authoritative resolution is the module's OWN mixed-bridge record, keyed
                // by the Swift-import name (the ABI-reported name minus the mis-attributed module). Prefer
                // it over BOTH the ABI module segment AND the unsupported-module fallback below: the
                // digester can just as well mis-attribute a local ObjC helper to an *unsupported* module
                // (CombineCocoa imports `Combine`), and degrading such a case to NSObject would silently
                // drop the correct base while the parse-time re-anchor keeps the real one — the two sites
                // must agree. The lookup is identity-checked against the USR's raw ObjC name (mirroring
                // the parse-time gate), so it does NOT fire for a genuinely external ObjC base or a
                // same-leaf-name collision: no matching same-module bridge record exists, and the
                // unsupported/USR/remap resolution below runs unchanged.
                if (currentModuleName != null && typeDatabase != null
                    && IsPureObjCClassUsr(classDecl.SuperclassUsr)
                    && TryResolveObjCBridgeSuperclass(
                        classDecl.DirectSuperclassName.Substring(dotIdx + 1),
                        ExtractObjCClassName(classDecl.SuperclassUsr),
                        currentModuleName, typeDatabase, out var bridgedBaseName))
                {
                    return bridgedBaseName;
                }

                // If the superclass is from an unsupported Apple module (XCTest, SwiftUI, etc.),
                // fall back to Foundation.NSObject — all ObjC-rooted types ultimately derive from it.
                // Source of truth is apple-frameworks.json's "unsupported" flag via
                // AppleFrameworkRegistry; do not duplicate the list here.
                if (AppleFrameworkRegistry.IsUnsupportedModule(module))
                    return "Foundation.NSObject";

                // A *pure* Objective-C superclass — one declared in ObjC headers and imported
                // into Swift under a stripped name (a Clang `swift_name`/NS_SWIFT_NAME attribute
                // or automatic prefix stripping): the ObjC class name carries a class prefix that
                // its Swift-exported name drops, so the superclass name carried in the ABI is the
                // shortened `<module>.<SwiftName>`. The dependency's C# binding for such a class is
                // produced by the ObjC ApiDefinition pipeline under its full ObjC name, not the
                // stripped Swift name, so a base reference built from the Swift superclass name
                // resolves to a type that does not exist. The authoritative ObjC class name is
                // encoded in the Clang superclass USR; use it for modules outside the curated Apple set.
                //
                // This must NOT fire for an @objc-exported *Swift* class (`@objc(<ObjCName>) open
                // class <SwiftName>`): although it too has a Clang USR, the dependency binds it via
                // the *Swift* pipeline under its Swift name, so the Swift superclass name on the
                // mapping path below is the correct reference. The USR form is the discriminator —
                // a pure ObjC class is the bare `c:objc(cs)<Name>`, whereas an @objc Swift class
                // carries a Swift-module origin marker `c:@M@<module>@objc(cs)<Name>`.
                // Apple superclasses keep their ObjC name in Swift (or are handled by the remap
                // table), so they stay on the mapping path below and are unaffected.
                if (!AppleFrameworkRegistry.IsKnownModule(module)
                    && IsPureObjCClassUsr(classDecl.SuperclassUsr))
                {
                    // Since a dependency may bind such a class under its Swift-import name instead —
                    // it does so exactly when its own Swift ABI referenced the type, which only that
                    // dependency's generation can know — the raw ObjC name below is a guess unless the
                    // dependency says otherwise. Its module database does say so: a record carrying an
                    // ObjC runtime name distinct from its C# name is one that took the Swift-import
                    // spelling, and its C# projection is the type a base reference must name. Records
                    // without that marker bound under the ObjC name, so they fall through unchanged.
                    if (typeDatabase != null
                        && SwiftTypeName.TryFromModuleQualifiedName(classDecl.DirectSuperclassName, out var depKey)
                        && typeDatabase.TryGetTypeRecord(depKey, out var depRecord)
                        && depRecord.Kind == TypeRecordKind.Class
                        && depRecord.Flags.HasFlag(TypeRecordFlags.ObjCBridged)
                        && depRecord.ObjCRuntimeName != null
                        && depRecord.ObjCRuntimeName == ExtractObjCClassName(classDecl.SuperclassUsr))
                    {
                        return depRecord.CSharpTypeName.ToString();
                    }

                    // The dependency's companion declares the class under its .NET acronym spelling
                    // (NSURLBox is declared NSUrlBox), so the base reference must name it that way.
                    var objcName = ExtractObjCClassName(classDecl.SuperclassUsr);
                    if (!string.IsNullOrEmpty(objcName))
                        return $"{MapSwiftModuleToNetNamespace(module)}.{ObjC.ObjCTypeMapper.MapClassName(objcName)}";
                }
            }

            return MapQualifiedTypeToNet(classDecl.DirectSuperclassName);
        }

        /// <summary>
        /// Resolves a same-module ObjC superclass against the current module's mixed ObjC-bridge
        /// records. <paramref name="superclassSimpleName"/> is the superclass's Swift-import name (the
        /// ABI-reported name without its — possibly mis-attributed — module segment); the bridge record
        /// synthesized by <see cref="ObjC.ObjCBridgeRecordFactory"/> is keyed
        /// <c>{currentModule}.{swiftImportName}</c>, so a candidate match means an ObjC class of that
        /// import name is declared in this framework. <paramref name="expectedRawObjCName"/> is the raw
        /// ObjC class name extracted from the superclass USR; the record's ObjC identity — its
        /// <see cref="TypeRecord.ObjCRuntimeName"/> when the projection was renamed to the type's
        /// Swift-import name, else the projection's own leaf — must equal it. This
        /// identity check mirrors the parse-time gate and prevents a false positive when a module hosts
        /// BOTH a local ObjC helper and an unrelated Swift class whose genuinely-external ObjC base
        /// happens to share the same Swift-import leaf name but a different USR. Returns false when no
        /// such record exists (a genuinely external ObjC base) or the raw names disagree, leaving the
        /// caller's ABI/USR resolution unchanged.
        /// <para>
        /// A record marked <see cref="TypeRecordFlags.Unemittable"/> is a class the companion does not
        /// declare, because its base-class chain reaches a class with no .NET binding. The nearest
        /// declared ancestor then lies above that unbound class, so the base is
        /// <c>Foundation.NSObject</c>, as for a superclass from a module with no .NET binding.
        /// </para>
        /// </summary>
        private static bool TryResolveObjCBridgeSuperclass(
            string superclassSimpleName,
            string? expectedRawObjCName,
            string currentModuleName,
            ITypeDatabase typeDatabase,
            [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out string? csharpBaseName)
        {
            csharpBaseName = null;
            if (expectedRawObjCName == null)
                return false;
            if (!SwiftTypeName.TryFromModuleQualifiedName(
                    $"{currentModuleName}.{superclassSimpleName}", out var key))
                return false;
            if (typeDatabase.TryGetTypeRecord(key, out var record)
                && record.Kind == TypeRecordKind.Class
                && record.Flags.HasFlag(TypeRecordFlags.ObjCBridged)
                && (record.ObjCRuntimeName ?? record.CSharpTypeName.Name) == expectedRawObjCName)
            {
                csharpBaseName = record.Flags.HasFlag(TypeRecordFlags.Unemittable)
                    ? "Foundation.NSObject"
                    : record.CSharpTypeName.ToString();
                return true;
            }
            return false;
        }

        /// <summary>
        /// Determines whether a Clang class USR denotes a <em>pure</em> Objective-C class — one
        /// declared in Objective-C headers — as opposed to an <c>@objc</c>-exported Swift class.
        /// A pure ObjC class has the bare Clang form <c>c:objc(cs)&lt;Name&gt;</c>; an <c>@objc</c>
        /// Swift class carries a Swift-module origin marker (<c>c:@M@&lt;module&gt;@objc(cs)&lt;Name&gt;</c>),
        /// so the absence of that marker (i.e. the USR starting with <c>c:objc(cs)</c>) is the
        /// discriminator. Only the pure ObjC case is bound by a dependency's ObjC ApiDefinition
        /// pipeline under its ObjC name.
        /// </summary>
        internal static bool IsPureObjCClassUsr(string? usr)
            => usr != null && usr.StartsWith("c:objc(cs)", System.StringComparison.Ordinal);

        /// <summary>
        /// Extracts the Objective-C class name from a Clang class USR of the form
        /// <c>c:objc(cs)&lt;ClassName&gt;</c> (e.g. <c>c:objc(cs)MyClass</c> → <c>MyClass</c>).
        /// Returns <c>null</c> when the USR is null or is not a Clang ObjC class USR.
        /// </summary>
        internal static string? ExtractObjCClassName(string? usr)
        {
            const string marker = "objc(cs)";
            if (usr == null)
                return null;
            var idx = usr.IndexOf(marker, System.StringComparison.Ordinal);
            if (idx < 0)
                return null;
            var name = usr.Substring(idx + marker.Length);
            return name.Length > 0 ? name : null;
        }

        /// <summary>
        /// Checks if a P/Invoke type string represents bool, which requires
        /// [MarshalAs(UnmanagedType.U1)] for LibraryImport compatibility.
        /// Used for both parameter and return type marshalling.
        /// </summary>
        public static bool IsBoolType(string type) => type == "bool";

        /// <summary>
        /// The <c>[MarshalAs]</c> attribute for a bool P/Invoke parameter. Fully qualified because the
        /// emitted code lands inside `namespace &lt;SwiftModule&gt;`, where a public Swift type projected
        /// as `MarshalAs` or `UnmanagedType` would otherwise capture the reference.
        /// </summary>
        public const string BoolPInvokeParamAttribute = "[global::System.Runtime.InteropServices.MarshalAs(global::System.Runtime.InteropServices.UnmanagedType.U1)]";

        /// <summary>The <c>[return:]</c> form of <see cref="BoolPInvokeParamAttribute"/>.</summary>
        public const string BoolPInvokeReturnAttribute = "[return: global::System.Runtime.InteropServices.MarshalAs(global::System.Runtime.InteropServices.UnmanagedType.U1)]";

        /// <summary>
        /// The <c>[return:]</c> marshalling for a Bool returned by a <c>CallConvSwift</c> callee. Swift
        /// returns Bool as an i1 whose bits above bit 0 are undefined, while
        /// <see cref="BoolPInvokeReturnAttribute"/> reads any nonzero byte as true, so the runtime's
        /// marshaller decodes bit 0.
        /// </summary>
        public const string SwiftBoolPInvokeReturnAttribute = "[return: global::System.Runtime.InteropServices.Marshalling.MarshalUsing(typeof(global::Swift.Runtime.Marshalling.SwiftBoolMarshaller))]";

        /// <summary>
        /// Checks if a Swift type spec represents Bool, which requires conversion in callbacks.
        /// </summary>
        public static bool IsBoolType(TypeSpec typeSpec)
        {
            return typeSpec is NamedTypeSpec namedType && namedType.Name == "Swift.Bool";
        }

        /// <summary>
        /// Checks if a type name represents a Swift primitive type.
        /// </summary>
        public static bool IsSwiftPrimitive(string typeName)
        {
            return typeName switch
            {
                "Swift.Int" or "Swift.Int8" or "Swift.Int16" or "Swift.Int32" or "Swift.Int64" => true,
                "Swift.UInt" or "Swift.UInt8" or "Swift.UInt16" or "Swift.UInt32" or "Swift.UInt64" => true,
                "Swift.Float" or "Swift.Double" => true,
                "Swift.Bool" => true,
                "CoreFoundation.CGFloat" => true,
                "CoreFoundation.CGSize" or "CoreFoundation.CGPoint" or "CoreFoundation.CGRect" => true,
                _ => false,
            };
        }

        /// <summary>
        /// Maps a Swift primitive type name to its C# type name (e.g. <c>Swift.Int32</c> → <c>int</c>,
        /// <c>CoreFoundation.CGFloat</c> → <c>NFloat</c>). Single source of truth for the closure-bridge
        /// callback-parameter mappers; non-primitive names fall back to <c>nint</c> (pointer ABI).
        /// </summary>
        public static string MapSwiftPrimitiveToCSharpType(string swiftName)
        {
            return swiftName switch
            {
                "Swift.Bool" => "bool",
                "Swift.Int" => "nint",
                "Swift.UInt" => "nuint",
                "Swift.Int8" => "sbyte",
                "Swift.UInt8" => "byte",
                "Swift.Int16" => "short",
                "Swift.UInt16" => "ushort",
                "Swift.Int32" => "int",
                "Swift.UInt32" => "uint",
                "Swift.Int64" => "long",
                "Swift.UInt64" => "ulong",
                "Swift.Float" => "float",
                "Swift.Double" => "double",
                "CoreFoundation.CGFloat" => "NFloat",
                _ => "nint"
            };
        }

        /// <summary>
        /// Swift type aliases that resolve to primitives.
        /// </summary>
        public static readonly Dictionary<string, string> TypeAliasToCSPrimitive = new(StringComparer.Ordinal)
        {
            { "Foundation.TimeInterval", "double" },
            // Apple's C-bridge modules (Darwin, AVFAudio, …) expose typealiases for stdlib
            // primitives that the swiftinterface scanner doesn't materialize as type
            // records. Without these entries the closure-parameter gate at
            // ClosureHandler.IsSupportedClosureParameterType rejects any signature that
            // names them — eg RealityFoundation's AudioGenerator PlayAudio render
            // handler `(UnsafeMutablePointer<AudioBufferList>) -> OSStatus`.
            // Values are C# keywords (not CTS short names) because
            // TypeProjectionFactory.TryGetPureProjection emits them verbatim
            // via `new BlittableProjection(aliasCsName)` — the result becomes
            // the literal C# identifier in generated signatures, so "int32"
            // would not compile while "int" does. Keep this dict's value
            // contract identical to the "double" entry above. PrimitiveAliasStrategy
            // mirrors the same keys when mapping to the underlying Swift type.
            { "Darwin.OSStatus", "int" },
            // AVFAudio count aliases. Note the spelling: the AVFoundation
            // overlay re-exports these under both `AVFAudio.` (the ABI-mangled
            // module) and `AVFoundation.`; the gate sees the AVFAudio form.
            { "AVFAudio.AVAudioFrameCount", "uint" },
            { "AVFAudio.AVAudioChannelCount", "uint" },
            { "AVFAudio.AVAudioPacketCount", "uint" },
            { "AVFAudio.AVAudioFramePosition", "long" },
        };

        /// <summary>
        /// Checks if a C# type name belongs to a CoreFoundation framework namespace.
        /// CoreFoundation types inherit from INativeObject (not NSObject), requiring
        /// GetINativeObject instead of GetNSObject for bridging.
        /// </summary>
        public static bool IsCoreFoundationType(string typeName)
        {
            return typeName.StartsWith("CoreText.") ||
                   typeName.StartsWith("CoreGraphics.") ||
                   typeName.StartsWith("CoreImage.") ||
                   typeName.StartsWith("CoreAnimation.") ||
                   typeName.StartsWith("CoreMedia.") ||
                   typeName.StartsWith("CoreVideo.") ||
                   typeName.StartsWith("Security.") ||
                   typeName.StartsWith("CoreFoundation.");
        }

        /// <summary>
        /// The statement that takes the +1 a Swift-side consumer of an ObjC object handle releases,
        /// for a handle read off an object the C# side keeps owning (a closure adapter bridging a
        /// Foundation peer back into Swift). Retained isa-dispatched, since an NSObject-rooted
        /// payload needs <c>objc_retain</c> rather than <c>swift_retain</c>, and null-tolerant. A
        /// P/Invoke argument handed to a consuming callee does not use this bare retain: it goes
        /// through the rollback-capable <c>OwnedArgument.ObjectTransfer</c> lease
        /// (<c>MarshalPlan.OwnedHandOverHandle</c>).
        /// </summary>
        public static string ObjCHandleHandOverStatement(string handleExpression)
            => $"global::Swift.Runtime.Arc.UnknownObjectRetain({handleExpression});";

        /// <summary>
        /// Formats the correct ObjC bridge call for a given type, dispatching between
        /// GetNSObject (for NSObject subclasses) and GetINativeObject (for CoreFoundation types).
        /// </summary>
        /// <param name="publicType">The C# public type name (e.g., "UIKit.UIImage", "CoreText.CTFont").</param>
        /// <param name="resultExpr">The expression holding the IntPtr result.</param>
        /// <param name="nonNull">If true, appends ! for non-null assertion.</param>
        /// <summary>
        /// The object pointer of an Objective-C result a Swift member returned, as a C# expression.
        /// Swift returns a result <c>@owned</c>: a native call hands the object back at +1, a
        /// <c>@_cdecl</c> wrapper hands it back through <c>passRetained</c>, and a wrapper that returns
        /// through a result buffer leaves the +1 in the buffer, whose first word is the object (a
        /// struct over one NSString, such as <c>RunLoop.Mode</c>, is laid out as that string). The
        /// reader has to take that reference over (<c>ownsReference: true</c>) exactly once.
        /// </summary>
        public static string ReturnedObjectPointer(string resultName, ReturnStrategy strategy)
            => strategy == ReturnStrategy.IndirectResult ? $"*(global::System.IntPtr*)({resultName})" : resultName;

        public static string FormatObjCBridgeCall(string publicType, string resultExpr, bool nonNull = false, bool ownsReference = false)
        {
            var suffix = nonNull ? "!" : "";
            // GetINativeObject<T>(ptr, owns) handles both CF and NSObject types uniformly.
            // owns=true: wrapper takes ownership of +1 reference without adding another retain.
            // owns=false: wrapper adds DangerousRetain (caller must balance with DangerousRelease).
            if (IsCoreFoundationType(publicType) || ownsReference)
                return $"ObjCRuntime.Runtime.GetINativeObject<{publicType}>({resultExpr}, {(ownsReference ? "true" : "false")}){suffix}";
            return $"ObjCRuntime.Runtime.GetNSObject<{publicType}>({resultExpr}){suffix}";
        }
    }
}
