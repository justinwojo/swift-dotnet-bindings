// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using Microsoft.Extensions.Logging;
using static BindingsGeneration.ExtensionMarshallingHelper;

namespace BindingsGeneration;

/// <summary>
/// Emits C# static extension classes for cross-module type extensions.
///
/// When module B extends a type from module A, the ABI parser creates a ClassDecl
/// with both original and extension members merged. ClassHandler detects this via
/// ClassDecl.SwiftTypeName.Module != ModuleDecl.Name and delegates here.
///
/// This emitter:
/// 1. Filters to only members from the current module (extension members)
/// 2. Emits a static extension class: {TypeName}{CurrentModule}Extensions
/// 3. Instance methods → `public static RetType Method(this OrigType self, params...)`
/// 4. Properties → Get/Set extension method pairs
/// 5. P/Invoke uses existing mangled names (no Swift wrappers needed)
/// </summary>
public static partial class CrossModuleExtensionEmitter
{
    /// <summary>
    /// Dispatches to the class- or struct-receiver emission path based on the foreign
    /// receiver's TypeDecl shape. ClassHandler and FrozenStructHandler both call into
    /// this entry point when they observe a cross-module receiver (decl module ≠ current
    /// emission module). Enum and non-frozen struct receivers are not currently routed
    /// here and remain skipped at the parser gate (SwiftABIParser.HandleTypeDecl).
    /// </summary>
    public static void Emit(
        CSharpWriter csWriter,
        SwiftWriter swiftWriter,
        TypeDecl typeDecl,
        ModuleDecl moduleDecl,
        Conductor conductor,
        IEnvironment env,
        ILogger logger,
        TypeHandlerContext? context = null,
        Action<IEnumerable<BaseDecl>, TypeHandlerContext>? recurseNestedTypes = null)
    {
        switch (typeDecl)
        {
            case ClassDecl classDecl:
                Emit(csWriter, swiftWriter, classDecl, moduleDecl, conductor, env, logger, context, recurseNestedTypes);
                break;
            case StructDecl structDecl:
                EmitStruct(csWriter, swiftWriter, structDecl, moduleDecl, conductor, env, logger, context, recurseNestedTypes);
                break;
            default:
                logger.LogDebug("Cross-module extension on {Kind} '{Name}' not supported.",
                    typeDecl.GetType().Name, typeDecl.Name);
                break;
        }
    }

    /// <summary>
    /// Emits a C# static extension class for cross-module type extensions.
    /// </summary>
    public static void Emit(
        CSharpWriter csWriter,
        SwiftWriter swiftWriter,
        ClassDecl classDecl,
        ModuleDecl moduleDecl,
        Conductor conductor,
        IEnvironment env,
        ILogger logger,
        TypeHandlerContext? context = null,
        Action<IEnumerable<BaseDecl>, TypeHandlerContext>? recurseNestedTypes = null)
    {
        var typeDatabase = env.TypeDatabase;
        var origModule = classDecl.SwiftTypeName.Module;
        var currentModule = moduleDecl.Name;

        // Resolve the C# type name for the original type
        var origCSharpType = ResolveOriginalTypeCSharpName(classDecl, typeDatabase, conductor.NamespacePatternResolver);

        // When the receiver fell back to a base class (e.g., Foundation.JSONDecoder maps to
        // Foundation.NSObject in FoundationDatabase.xml), emitting extension methods on the
        // fallback type is unsafe — the extension would also bind to unrelated NSObject
        // instances and we can't enforce the runtime type. Detect via Swift-name-vs-C#-name
        // mismatch on the resolved TypeRecord and skip; legitimate bound Swift class receivers
        // (where Swift name == resolved C# name) still flow through.
        bool fellBackToBase = typeDatabase.TryGetTypeRecord(classDecl.SwiftTypeName, out var origRecord)
            && !string.Equals(classDecl.SwiftTypeName.Name,
                              origRecord.CSharpTypeName.Name,
                              StringComparison.Ordinal);
        if (fellBackToBase)
        {
            logger.LogInformation(
                "Cross-module extension {Type} from {Module}: receiver fell back to {Resolved}; skipping to avoid unsafe extension on a base class.",
                classDecl.Name, currentModule, origCSharpType);
            RecordUnboundReceiverMembers(classDecl, moduleDecl,
                $"the receiver resolves to its base class '{origCSharpType}' in the type database, and an extension "
                + "on the base class would also bind to unrelated instances.", context?.GetEmissionContext());
            return;
        }

        // Collect members from the current module only
        var methods = new List<MethodDecl>();
        var properties = new List<PropertyDecl>();

        foreach (var method in classDecl.Methods)
        {
            if (method.ModuleDecl?.Name != currentModule)
                continue;
            if (method.IsConstructor)
            {
                RecordUnboundCrossModuleMember(method, classDecl, moduleDecl, ConstructorNotBound, context?.GetEmissionContext());
                continue;
            }
            // SPI / @usableFromInline-internal methods are visible at C# level
            // but the wrapper trampoline (compiled outside the SPI group) cannot resolve them.
            if (method.IsModuleInternal || method.IsSpiProtected)
                continue;
            methods.Add(method);
        }

        foreach (var property in classDecl.Properties)
        {
            if (property.ModuleDecl?.Name != currentModule)
                continue;
            if (property.IsModuleInternal || property.IsSpiProtected)
                continue;
            properties.Add(property);
        }

        // Nested type definitions added via `extension ForeignModule.ForeignType { struct Nested {} }`
        // surface as TypeDecl children whose ModuleDecl is the current module. These are physically
        // emitted in the current module's binding assembly under a partial-class wrapper of the
        // foreign type so consumers can reference them as `CurrentModule.ForeignType.Nested`.
        // Member-only extensions (no nested types) still take the methods/properties-only path below.
        RecordUnboundSubscriptsAndOperators(classDecl, moduleDecl, context?.GetEmissionContext());

        var nestedTypes = classDecl.Types
            .Where(t => t.ModuleDecl != null && t.ModuleDecl.Name == currentModule)
            .ToList();

        if (methods.Count == 0 && properties.Count == 0 && nestedTypes.Count == 0)
        {
            logger.LogDebug("Cross-module extension {Type} from {Module}: no members or nested types from current module, skipping.",
                classDecl.Name, currentModule);
            return;
        }

        int emittedCount = 0;

        if (methods.Count > 0 || properties.Count > 0)
        {
            var className = $"{classDecl.Name}{currentModule}Extensions";
            var wrapperLibPath = typeDatabase.AsyncLibraryName ?? "libSwiftBindings";
            var moduleLibPath = typeDatabase.GetLibraryPath(currentModule);

            // Checkpoint before opening the class shell. Each member below is gated by its
            // own TryEmit* call; if every one fails (e.g. all members are unsupported
            // closure/async shapes), we roll the buffer back to here so no empty
            // `public static partial class FooExtensions { }` is left in the output.
            var classCheckpoint = csWriter.Checkpoint();

            csWriter.WriteLine();
            csWriter.WriteLine($"/// <summary>");
            csWriter.WriteLine($"/// Extension methods for {classDecl.Name} defined in {currentModule}.");
            csWriter.WriteLine($"/// </summary>");
            csWriter.WriteLine($"public static partial class {className}");
            csWriter.WriteLine("{");
            csWriter.Indent++;

            var emittedSignatures = new ExtensionSignatureClaims(methods, typeDatabase);
            var declined = new List<BaseDecl>();
            var bound = new HashSet<string>(StringComparer.Ordinal);
            // Trampoline P/Invokes accumulate here so the NativeMethods block can emit
            // their Cdecl declarations alongside the existing Swift-conv P/Invokes.
            var trampolinePinvokes = new List<ClassTrampolinePInvokeInfo>();
            // The full Swift name: a nested receiver (`Outer.Inner`) is spelled through its outer types.
            var origSwiftTypeQualified = classDecl.SwiftTypeName.ModuleQualifiedName;
            // The members bound on the direct path, the only ones whose bodies call a NativeMethods
            // P/Invoke of their own. One routed through a trampoline, withdrawn for an absent Apple
            // type, or withheld because another member holds its C# signature declares none, so the
            // NativeMethods pass below leaves no P/Invoke nothing calls.
            var directlyEmitted = new HashSet<BaseDecl>(ReferenceEqualityComparer.Instance);

            // Emit properties as Get/Set methods
            foreach (var property in properties)
            {
                // Withdraw before classification: an Apple type absent from the .NET surface would
                // resolve to a phantom bridged record and dangle in the getter/setter body.
                if (TryWithdrawAbsentAppleProperty(csWriter, property, classDecl, typeDatabase, context?.GetEmissionContext()))
                    continue;

                if (TryEmitPropertyExtension(csWriter, property, classDecl, origCSharpType, moduleLibPath, wrapperLibPath, currentModule, typeDatabase, emittedSignatures, context?.GetEmissionContext(), logger))
                {
                    emittedCount++;
                    bound.Add(BindKey(property));
                    directlyEmitted.Add(property);
                }
                else
                {
                    declined.Add(property);
                }
            }

            // Emit methods. The trampoline paths are tried first and the simple
            // direct-CallConvSwift path is the fallback for shapes they cannot express.
            //
            // The order used to be the other way round, which handed the direct path every member
            // whose signature happened to be simple enough for it — an all-primitive instance
            // method reached Swift through a raw mangled symbol under CallConvSwift with an
            // untyped self in the self register. That is a route chosen by signature shape, and a
            // signature being simple today is not a property the binding can rely on. A trampoline
            // is the same call through a @_cdecl entry point this repo emits and controls, so it
            // is the route to prefer wherever it can be built; the direct path stays for the
            // shapes it cannot (a struct return, a frozen-struct parameter) rather than
            // disappearing, so no member loses its emission to the reorder.
            foreach (var method in methods)
            {
                if (method.IsAccessor)
                    continue; // Property accessors handled above

                // Withdraw before any TryEmit path: an absent Apple type in the return or a
                // parameter is unmarshalable by every path (direct, async, or closure trampoline),
                // and the coarse cdecl classifier below would otherwise accept it as an ObjC-class
                // pointer and emit a dangling reference.
                if (TryWithdrawAbsentAppleMethod(csWriter, method, classDecl, typeDatabase, context?.GetEmissionContext()))
                    continue;

                // A member lifted to async by its isolation is awaited, and from that async body Swift
                // would bind a same-named declared-async sibling that accepts the call in its place,
                // one the receiver's own module declares included (IHandler's twin of this refusal).
                if (SwiftOverloadCallPinning.LiftedCallWinner(method, typeDatabase) is { } liftedCallWinner)
                {
                    RecordDecline(method, classDecl, SkipReason.AmbiguousSwiftOverloadCall,
                        SwiftOverloadCallPinning.LiftedCallSkipDetail(method, liftedCallWinner), context?.GetEmissionContext());
                    UnsupportedCommentEmitter.EmitMemberSkipped(csWriter, method.Name, BindingItemKind.Method,
                        SkipReason.AmbiguousSwiftOverloadCall, containingDecl: classDecl);
                    continue;
                }

                if (TryEmitAsyncOrThrowsExtensionTrampoline(
                        csWriter, swiftWriter, method, classDecl, origCSharpType, origSwiftTypeQualified,
                        wrapperLibPath, currentModule, typeDatabase, emittedSignatures, trampolinePinvokes, context, logger))
                {
                    emittedCount++;
                    bound.Add(BindKey(method));
                    continue;
                }

                if (TryEmitClosureMethodExtensionTrampoline(
                        csWriter, swiftWriter, method, classDecl, origCSharpType, origSwiftTypeQualified,
                        wrapperLibPath, currentModule, typeDatabase, emittedSignatures, trampolinePinvokes, context, logger))
                {
                    emittedCount++;
                    bound.Add(BindKey(method));
                    continue;
                }

                if (TryEmitMethodExtension(csWriter, method, classDecl, origCSharpType, moduleLibPath, wrapperLibPath, currentModule, typeDatabase, emittedSignatures, context?.GetEmissionContext(), logger))
                {
                    emittedCount++;
                    bound.Add(BindKey(method));
                    directlyEmitted.Add(method);
                }
                else
                {
                    declined.Add(method);
                }
            }
            RecordDeclinedUnlessBound(declined, bound, emittedSignatures, classDecl, moduleDecl, context?.GetEmissionContext());

            // Emit NativeMethods if we emitted anything
            if (emittedCount > 0)
            {
                csWriter.WriteLine();
                csWriter.WriteLine("private static partial class NativeMethods");
                csWriter.WriteLine("{");
                csWriter.Indent++;

                // The promoted emission symbol for a wrapper-lib member lives off the decl (on the
                // per-method ModuleEmissionContext side table), so the native-method P/Invokes read
                // their entry-point base from there rather than the decl's pre-promotion silgen
                // symbol. Falls back to MangledName when unrecorded (the common no-promotion case).
                var emissionContext = context?.GetEmissionContext();

                foreach (var property in properties)
                {
                    if (!directlyEmitted.Contains(property))
                        continue;
                    EmitPropertyNativeMethods(csWriter, property, classDecl, moduleLibPath, wrapperLibPath, typeDatabase, emissionContext, logger);
                }

                foreach (var method in methods)
                {
                    if (!directlyEmitted.Contains(method))
                        continue;
                    EmitMethodNativeMethod(csWriter, method, classDecl, moduleLibPath, wrapperLibPath, typeDatabase, emissionContext, logger);
                }

                foreach (var info in trampolinePinvokes)
                {
                    // Trampoline P/Invokes pass closure pairs as `delegate*<...>`,
                    // which require the `unsafe` modifier on the P/Invoke declaration.
                    PInvokeEmitHelper.EmitDeclaration(csWriter, new PInvokeEmissionInfo
                    {
                        LibraryPath = wrapperLibPath,
                        EntryPoint = info.EntryPoint,
                        MethodName = info.MethodName,
                        ReturnType = info.ReturnType,
                        ParametersString = string.Join(", ", info.Parameters),
                        CallingConvention = PInvokeCallingConvention.Cdecl,
                        Visibility = PInvokeVisibility.Internal,
                        IsUnsafe = true,
                    });
                    csWriter.WriteLine();
                }

                csWriter.Indent--;
                csWriter.WriteLine("}");
            }

            csWriter.Indent--;
            csWriter.WriteLine("}");
            csWriter.WriteLine();

            if (emittedCount > 0)
            {
                logger.LogInformation("Emitted {Count} cross-module extension members for {Type} from {Module}",
                    emittedCount, classDecl.Name, currentModule);
            }
            else
            {
                // No member survived its TryEmit* gate — discard the empty class shell
                // and its doc-comment rather than emitting a dead `public static partial
                // class FooExtensions { }`.
                csWriter.RollbackTo(classCheckpoint);
                logger.LogDebug("Cross-module extension {Type} from {Module}: all members unemittable, suppressing empty class shell.",
                    classDecl.Name, currentModule);
            }
        }

        // Nested type definitions added via `extension ForeignModule.ForeignType { struct Nested {} }`
        // are physically emitted in the current module's binding assembly under a `partial class`
        // wrapper named after the foreign receiver, so consumers reference them as
        // `CurrentModule.ForeignType.Nested`. The wrapper itself is intentionally `partial` because
        // multiple current-module extensions on the same foreign type can each contribute nested
        // declarations and must combine at compile time.
        if (nestedTypes.Count > 0 && recurseNestedTypes != null && context != null)
        {
            csWriter.WriteLine();
            csWriter.WriteLine($"/// <summary>");
            csWriter.WriteLine($"/// Nested types defined for {classDecl.Name} in {currentModule}.");
            csWriter.WriteLine($"/// </summary>");
            // Named like the receiver's own C# leaf, which every reference to the nested types
            // spells (`Vec.Nested` for Swift `vec`, `Event.Nested` for the keyword-named `event`).
            var receiverLeaf = NameProvider.GetNaturalTypeLeafName(classDecl);
            csWriter.WriteLine($"public partial class {receiverLeaf}");
            csWriter.WriteLine("{");
            csWriter.Indent++;

            var emissionCtx = context.GetEmissionContext();
            emissionCtx?.PushTypeNesting(receiverLeaf);
            try
            {
                recurseNestedTypes(nestedTypes, context);
            }
            finally
            {
                emissionCtx?.PopTypeNesting();
            }

            csWriter.Indent--;
            csWriter.WriteLine("}");
            csWriter.WriteLine();

            logger.LogInformation("Emitted {Count} cross-module nested types for {Type} from {Module}",
                nestedTypes.Count, classDecl.Name, currentModule);
        }
    }

    // ==================== Absent-Apple ingress gate ====================

    private const string ConstructorNotBound =
        "initializers an extension adds to a foreign type are not bound.";

    private const string ShapeNotBound =
        "the cross-module extension path cannot bind this member's signature.";

    private const string SubscriptNotBound =
        "subscripts an extension adds to a foreign type are not bound.";

    private const string OperatorNotBound =
        "operators an extension declares on a foreign type are not bound.";

    /// <summary>
    /// Reports every member and nested type the current module adds to a foreign receiver this path
    /// does not bind at all, so an extension the receiver gates turn away is not a silent loss.
    /// </summary>
    private static void RecordUnboundReceiverMembers(
        TypeDecl receiver, ModuleDecl moduleDecl, string why, ModuleEmissionContext? emissionContext,
        bool includeNestedTypes = true)
    {
        var currentModule = moduleDecl.Name;
        foreach (var method in receiver.Methods)
        {
            if (method.ModuleDecl?.Name == currentModule && !method.IsAccessor)
                RecordUnboundCrossModuleMember(method, receiver, moduleDecl, why, emissionContext);
        }
        foreach (var property in receiver.Properties)
        {
            if (property.ModuleDecl?.Name == currentModule)
                RecordUnboundCrossModuleMember(property, receiver, moduleDecl, why, emissionContext);
        }
        RecordUnboundSubscriptsAndOperators(receiver, moduleDecl, emissionContext, why);
        // A member-level row, not RecordTypeSkipped: the skipped-type set feeds signature validation,
        // and a nested type withheld here must not turn away members elsewhere that name it.
        foreach (var nested in includeNestedTypes ? receiver.Types : Enumerable.Empty<TypeDecl>())
        {
            if (nested.ModuleDecl?.Name == currentModule)
                ReportCollector.RecordMemberSkipped(DeclIdFactory.ForType(nested), receiver,
                    SkipReason.UnsupportedSignature,
                    $"Extension on foreign type '{receiver.SwiftTypeName.ModuleQualifiedName}': {why}");
        }
    }

    /// <summary>
    /// Reports the subscripts and operators the current module adds to a foreign receiver; this path
    /// binds neither, and the handlers' own operator emission never runs for a cross-module receiver.
    /// </summary>
    private static void RecordUnboundSubscriptsAndOperators(
        TypeDecl receiver, ModuleDecl moduleDecl, ModuleEmissionContext? emissionContext, string? why = null)
    {
        foreach (var subscript in receiver.Subscripts)
        {
            if (subscript.ModuleDecl?.Name == moduleDecl.Name)
                RecordUnboundCrossModuleMember(subscript, receiver, moduleDecl, why ?? SubscriptNotBound, emissionContext);
        }
        foreach (var op in receiver.Operators)
        {
            if (op.ModuleDecl?.Name == moduleDecl.Name)
                RecordUnboundCrossModuleMember(op, receiver, moduleDecl, why ?? OperatorNotBound, emissionContext);
        }
    }

    /// <summary>
    /// Reports the members a receiver's TryEmit* gates declined, except one whose declaration was bound
    /// under another entry (a duplicate ABI entry for the same symbol fails only the signature claim).
    /// A member withheld because another member holds its C# signature is reported as that, naming the
    /// holder, rather than as a shape this path does not bind.
    /// </summary>
    private static void RecordDeclinedUnlessBound(
        List<BaseDecl> declined, HashSet<string> bound, ExtensionSignatureClaims claims, TypeDecl receiver,
        ModuleDecl moduleDecl, ModuleEmissionContext? emissionContext)
    {
        foreach (var member in declined)
        {
            if (bound.Contains(BindKey(member)))
                continue;
            if (claims.TryGetWithholding(member, out var holder, out var signature))
            {
                var (withheld, holding) = (DescribeSwiftMember(member), DescribeSwiftMember(holder));
                if (withheld == holding)
                    (withheld, holding) = (DescribeSwiftMemberWithResult(member), DescribeSwiftMemberWithResult(holder));
                RecordDecline(member, receiver, SkipReason.DuplicateSignature,
                    $"Extension on foreign type '{receiver.SwiftTypeName.ModuleQualifiedName}': '{withheld}' " +
                    $"would declare {signature}, which '{holding}' already declares, and no argument " +
                    "label or parameter type names it apart.", emissionContext);
                continue;
            }
            RecordUnboundCrossModuleMember(member, receiver, moduleDecl, ShapeNotBound, emissionContext);
        }
    }

    /// <summary>
    /// The C# parameter types a method's extension signature declares, as every claim of an
    /// <see cref="ExtensionSignatureClaims"/> spells them in its key and its rename reservation
    /// compares them: a closure as its delegate type, <c>Swift.String</c> as <c>string</c>, any other
    /// parameter a path takes as its resolved C# type. Null when a parameter has no projection on any
    /// path, so the method emits on none.
    /// </summary>
    internal static IReadOnlyList<string>? ClaimedParameterTypes(MethodDecl method, ITypeDatabase typeDatabase)
    {
        var types = new List<string>();
        foreach (var parameter in method.CSSignature.Skip(1))
        {
            if (parameter.SwiftTypeSpec is not { } spec || ClaimedParameterType(spec, typeDatabase) is not { } type)
                return null;
            types.Add(type);
        }
        return types;
    }

    private static string? ClaimedParameterType(TypeSpec spec, ITypeDatabase typeDatabase)
    {
        if (spec is ClosureTypeSpec closure)
            return TryClassifyClosureSpec("_", closure, typeDatabase)?.PublicCSharpType;
        if (spec is NamedTypeSpec { Name: "Swift.String" })
            return "string";
        return ClassifyParameterType(spec, typeDatabase) is null ? null : MapBoolType(ResolveCSharpTypeName(spec, typeDatabase));
    }

    /// <summary>
    /// The C# signatures one <c>{receiver}{module}Extensions</c> class declares, each with the member
    /// that holds it. Two Swift members of a foreign receiver can project onto one C# signature
    /// (<c>scale(by:)</c> and <c>scale(to:)</c> over the same parameter type); the first keeps the
    /// name it has always emitted under, and the later one takes the label- or type-derived name the
    /// type-body overload ladder gives a colliding member, so both stay callable. A rung names the
    /// later member only where it actually tells the two apart: a member whose labels and Swift
    /// parameter types are the holder's own (they differ by return type alone) gets no invented name
    /// that would hide they are the same call. It is withheld, and the receiver's decline pass
    /// reports it as a <see cref="SkipReason.DuplicateSignature"/> naming the member holding the
    /// signature. A rung never takes the name another method of the class emits under by its own
    /// name over parameters that may project alike (the same effects and the same C# parameter types
    /// the claims are keyed by, up to optionality, which a C# signature may not tell apart): that
    /// signature is the other member's, and taking it first would move every existing call to it
    /// onto a different Swift member.
    /// </summary>
    internal sealed class ExtensionSignatureClaims
    {
        private readonly Dictionary<string, BaseDecl> _holders = new(StringComparer.Ordinal);
        private readonly Dictionary<BaseDecl, (BaseDecl Holder, string Signature)> _withheld =
            new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<string, List<MethodDecl>> _naturalNameOwners = new(StringComparer.Ordinal);
        private readonly ITypeDatabase _typeDatabase;
        private readonly Dictionary<MethodDecl, IReadOnlyList<string>?> _claimedParameterTypes =
            new(ReferenceEqualityComparer.Instance);

        /// <param name="methods">Every method the class may emit, so a rung can leave each one's own
        /// name to it.</param>
        /// <param name="typeDatabase">Resolves the C# parameter types the claims are keyed by.</param>
        public ExtensionSignatureClaims(IEnumerable<MethodDecl> methods, ITypeDatabase typeDatabase)
        {
            _typeDatabase = typeDatabase;
            foreach (var method in methods)
            {
                if (method.IsAccessor) continue;
                var name = NaturalName(method);
                if (!_naturalNameOwners.TryGetValue(name, out var owners))
                    _naturalNameOwners[name] = owners = new List<MethodDecl>();
                owners.Add(method);
            }
        }

        /// <summary>
        /// Whether two methods' C# parameter lists may coincide: both async or both not (an async
        /// member takes a trailing CancellationToken), over the same C# parameter types the claim keys
        /// spell (<see cref="CrossModuleExtensionEmitter.ClaimedParameterTypes"/>) once optionality is set aside, since a nullable
        /// reference annotation does not tell two C# signatures apart. A Swift spelling the C#
        /// signature drops (<c>@escaping</c>, a closure's argument tuple) therefore tells nothing
        /// apart. A method whose parameters have no C# projection is never emitted (every claim path
        /// requires them), so it holds no signature and is alike to nothing.
        /// </summary>
        private bool MayProjectAlike(MethodDecl a, MethodDecl b)
        {
            if (a.IsAsync != b.IsAsync)
                return false;
            var aTypes = ClaimedParameterTypes(a);
            var bTypes = ClaimedParameterTypes(b);
            return aTypes is not null && bTypes is not null
                && aTypes.Select(t => t.Replace("?", "", StringComparison.Ordinal))
                    .SequenceEqual(bTypes.Select(t => t.Replace("?", "", StringComparison.Ordinal)), StringComparer.Ordinal);
        }

        private IReadOnlyList<string>? ClaimedParameterTypes(MethodDecl method)
        {
            if (!_claimedParameterTypes.TryGetValue(method, out var types))
                _claimedParameterTypes[method] = types = CrossModuleExtensionEmitter.ClaimedParameterTypes(method, _typeDatabase);
            return types;
        }

        /// <summary>
        /// The C# name a method of the class emits under when nothing renames it: its Swift name in
        /// Pascal case, with the <c>Async</c> suffix an async member's trampoline adds.
        /// </summary>
        private static string NaturalName(MethodDecl method)
        {
            var name = NameProvider.ToPascalCase(method.Name);
            return method.IsAsync && !name.EndsWith("Async", StringComparison.Ordinal) ? name + "Async" : name;
        }

        /// <summary>How many signatures are held.</summary>
        public int Count => _holders.Count;

        /// <summary>
        /// Claims the signature <paramref name="build"/> gives <paramref name="method"/> under its own
        /// name, or under the ladder's name when that is held. <paramref name="build"/> maps a
        /// Swift-level name input to the C# member name and the claim key that name occupies. Returns
        /// the C# name to emit under, or null when the member must not be emitted: a second ABI entry
        /// for a declaration already emitted (bound under its first entry, so it carries no row), or
        /// a member the ladder cannot name apart (withheld, with a row from the decline pass).
        /// </summary>
        public string? ClaimMethod(MethodDecl method, Func<string, (string Name, string Key)> build)
        {
            var natural = build(method.Name);
            if (TryClaim(natural.Key, method))
                return natural.Name;
            var holder = _holders[natural.Key];
            if (string.Equals(BindKey(holder), BindKey(method), StringComparison.Ordinal))
                return null;

            var labelInput = OverloadNameDisambiguator.BuildLabelDerivedNameInput(method);
            var holderMethod = holder as MethodDecl;
            var holderLabelInput = holderMethod is null ? null : OverloadNameDisambiguator.BuildLabelDerivedNameInput(holderMethod);
            if (TryRung(method, natural.Name, labelInput, holderLabelInput, build, OverloadNameOutcome.LabelDerived) is { } byLabel)
                return byLabel;

            var typeInput = OverloadNameDisambiguator.BuildTypeDerivedNameInput(method, labelInput);
            var holderTypeInput = holderMethod is null ? null : OverloadNameDisambiguator.BuildTypeDerivedNameInput(holderMethod, holderLabelInput!);
            if (TryRung(method, natural.Name, typeInput, holderTypeInput, build, OverloadNameOutcome.TypeDerived) is { } byType)
                return byType;

            _withheld[method] = (holder, natural.Key);
            return null;
        }

        /// <summary>
        /// Claims the signature <paramref name="nameInput"/> gives <paramref name="method"/>, when the
        /// input adds something to the method's own name, is not what the same rung gives the holder,
        /// and does not land on another method's own name, and records the rename in the overload
        /// ledger under the names this class declares. Returns the C# name, or null.
        /// </summary>
        private string? TryRung(MethodDecl method, string naturalName, string nameInput, string? holderNameInput,
            Func<string, (string Name, string Key)> build, OverloadNameOutcome outcome)
        {
            if (string.Equals(nameInput, method.Name, StringComparison.Ordinal)
                || string.Equals(nameInput, holderNameInput, StringComparison.Ordinal))
                return null;
            var candidate = build(nameInput);
            if (_naturalNameOwners.TryGetValue(candidate.Name, out var owners)
                && owners.Any(o => !ReferenceEquals(o, method) && MayProjectAlike(o, method)))
                return null;
            if (!TryClaim(candidate.Key, method))
                return null;
            _withheld.Remove(method);
            OverloadNameDisambiguator.RecordLaneAssignment(method, outcome, naturalName, candidate.Name);
            return candidate.Name;
        }

        /// <summary>
        /// Claims a property accessor's signature. A property has no labels to name it apart by, so a
        /// held signature withholds it (unless the holder is the same declaration's other ABI entry).
        /// </summary>
        public bool ClaimProperty(PropertyDecl property, string key)
        {
            if (TryClaim(key, property))
                return true;
            var holder = _holders[key];
            if (!string.Equals(BindKey(holder), BindKey(property), StringComparison.Ordinal))
                _withheld[property] = (holder, key);
            return false;
        }

        /// <summary>
        /// Holds <paramref name="key"/> for <paramref name="member"/> when it is free, so a later member
        /// cannot emit onto it; a signature already held keeps its holder.
        /// </summary>
        public void Reserve(string key, BaseDecl member) => _holders.TryAdd(key, member);

        /// <summary>
        /// Claims every one of <paramref name="keys"/>, the signatures a member this path synthesizes
        /// beside a declaration (a completion handler's Task overload) occupies, when none is held
        /// and no method of the class emits under <paramref name="name"/> by its own name (a native
        /// <c>async</c> twin is <c>FooAsync</c>). The synthesized member yields to every declared
        /// one, which owns its name.
        /// </summary>
        public bool TryClaimSynthesized(string name, IReadOnlyList<string> keys, BaseDecl member)
        {
            if (_naturalNameOwners.ContainsKey(name) || keys.Any(_holders.ContainsKey))
                return false;
            foreach (var key in keys)
                _holders.Add(key, member);
            return true;
        }

        /// <summary>
        /// Whether <paramref name="member"/> was withheld for a signature another member holds, and
        /// which.
        /// </summary>
        public bool TryGetWithholding(BaseDecl member, out BaseDecl holder, out string signature)
        {
            if (_withheld.TryGetValue(member, out var w))
            {
                holder = w.Holder;
                signature = DisplaySignature(w.Signature);
                return true;
            }
            holder = null!;
            signature = "";
            return false;
        }

        private bool TryClaim(string key, BaseDecl member) => _holders.TryAdd(key, member);

        /// <summary><c>instance:Scale(double)</c> as <c>Scale(double)</c>.</summary>
        private static string DisplaySignature(string key)
        {
            var paren = key.IndexOf('(');
            var colon = key.LastIndexOf(':', paren < 0 ? key.Length - 1 : paren);
            return colon < 0 ? key : key[(colon + 1)..];
        }
    }

    /// <summary>The Swift spelling of a declaration, for a report row: <c>scale(by:)</c>, or a property's name.</summary>
    private static string DescribeSwiftMember(BaseDecl member) => member switch
    {
        MethodDecl method => SwiftOverloadCallPinning.Describe(method),
        _ => member.Name,
    };

    /// <summary>
    /// <see cref="DescribeSwiftMember"/> with the result type, which tells apart two overloads Swift
    /// distinguishes by return type alone: <c>measure(_:) -&gt; Swift.Double</c>.
    /// </summary>
    private static string DescribeSwiftMemberWithResult(BaseDecl member) => member switch
    {
        MethodDecl { CSSignature.Count: > 0 } method => $"{DescribeSwiftMember(method)} -> {method.CSSignature[0].SwiftTypeSpec}",
        _ => DescribeSwiftMember(member),
    };

    /// <summary>
    /// The declaration a member entry stands for: its Swift symbol (a property's getter symbol), or the
    /// entry itself when it carries none, so two declarations never share a key.
    /// </summary>
    private static string BindKey(BaseDecl member)
    {
        var symbol = member switch
        {
            MethodDecl method => method.MangledName,
            PropertyDecl property => property.Accessors.OfType<GetAccessorDecl>().FirstOrDefault()?.Method.MangledName,
            _ => null,
        };
        return string.IsNullOrEmpty(symbol)
            ? $"entry:{System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(member)}"
            : symbol;
    }

    /// <summary>
    /// Reports one member the current module adds to a foreign receiver that this path does not bind.
    /// Internal and SPI members are not public surface. The interface pre-pass may bind the same
    /// member from the interface text (an Objective-C-module receiver); the row is written unless it
    /// did (<see cref="CarriedReceiverRows.PrePassBound"/>).
    /// </summary>
    private static void RecordUnboundCrossModuleMember(
        BaseDecl member, TypeDecl receiver, ModuleDecl moduleDecl, string why, ModuleEmissionContext? emissionContext)
        => RecordDecline(member, receiver, SkipReason.UnsupportedSignature,
            $"Extension on foreign type '{receiver.SwiftTypeName.ModuleQualifiedName}': {why}", emissionContext);

    private static void RecordDecline(
        BaseDecl member, TypeDecl receiver, SkipReason reason, string details, ModuleEmissionContext? emissionContext)
    {
        // The interface pre-pass ran before emission, so whether it bound this member is known here;
        // the row is written in place, where the report has always ordered it.
        if (emissionContext is not null
            && CarriedReceiverRows.PrePassBound(emissionContext, receiver.SwiftTypeName.ModuleQualifiedName, member))
            return;
        WriteDeclineRow(member, reason, details);
    }

    /// <summary>Writes the skip row of a member this path declined, unless it is not public surface.</summary>
    internal static void WriteDeclineRow(BaseDecl member, SkipReason reason, string details)
    {
        switch (member)
        {
            case MethodDecl { IsModuleInternal: false, IsSpiProtected: false } method:
                ReportCollector.RecordMemberSkipped(method, reason, details);
                break;
            case PropertyDecl { IsModuleInternal: false, IsSpiProtected: false } property:
                ReportCollector.RecordMemberSkipped(property, reason, details);
                break;
            case SubscriptDecl { IsModuleInternal: false, IsSpiProtected: false } subscript:
                ReportCollector.RecordMemberSkipped(subscript, reason, details);
                break;
            case OperatorDecl { UnderlyingMethod: { IsModuleInternal: false, IsSpiProtected: false } } op:
                ReportCollector.RecordMemberSkipped(op, reason, details);
                break;
        }
    }

    /// <summary>
    /// Absent-Apple ingress gate for a cross-module extension method. When the signature (return or
    /// any parameter) references an Apple-framework type absent from the .NET binding surface, the
    /// coarse cdecl classifier accepts it as a marshalable ObjC-class pointer and the emitter would
    /// print a reference to a type Microsoft.iOS never declares (e.g. the flattened
    /// <c>Foundation.CalendarComponent</c> → CS0234). Withdraw the whole member — a structured skip
    /// row (SWIFTBIND049) AND an <c>// Unsupported:</c> tombstone (SWIFTBIND025) — since neither the
    /// direct-dispatch nor the trampoline path can marshal an absent type. Both cross-module method
    /// emitters already reject a method on any incompatible param (no defaulted-param omission), so
    /// withdrawing on any absent-Apple signature type never suppresses an otherwise-emittable overload.
    /// </summary>
    private static bool TryWithdrawAbsentAppleMethod(
        CSharpWriter csWriter, MethodDecl method, TypeDecl receiver, ITypeDatabase typeDatabase,
        ModuleEmissionContext? emissionContext)
    {
        foreach (var arg in method.CSSignature)
        {
            if (ReferencesUnemittedType(arg.SwiftTypeSpec, typeDatabase, out var unemitted))
            {
                var unemittedDetails = DescribeUnemittedReference("The method signature", unemitted);
                RecordDecline(method, receiver, SkipReason.SkippedTypeReference, unemittedDetails, emissionContext);
                UnsupportedCommentEmitter.EmitMemberSkipped(
                    csWriter, method.Name, BindingItemKind.Method, SkipReason.SkippedTypeReference,
                    unemittedDetails, method.ParentDecl);
                return true;
            }
            if (!ReferencesAbsentAppleType(arg.SwiftTypeSpec, typeDatabase, out var offending))
                continue;

            var details = $"Method signature references framework type '{offending}' which is absent from the .NET binding surface; the member cannot be bound.";
            // The interface pre-pass can still bind this member by omitting a defaulted parameter of
            // the absent type, so the row is settled with its outcome.
            RecordDecline(method, receiver, SkipReason.AbsentFrameworkType, details, emissionContext);
            UnsupportedCommentEmitter.EmitMemberSkipped(
                csWriter, method.Name, BindingItemKind.Method, SkipReason.AbsentFrameworkType,
                details, method.ParentDecl);
            return true;
        }
        return false;
    }

    /// <summary>
    /// Absent-Apple ingress gate for a cross-module extension property — the getter/setter body
    /// resolves the property type straight off the (possibly absent) TypeRecord, so an absent Apple
    /// type dangles just as a method signature type would. Withdraws the member via the same
    /// report-row + tombstone path.
    /// </summary>
    private static bool TryWithdrawAbsentAppleProperty(
        CSharpWriter csWriter, PropertyDecl property, TypeDecl receiver, ITypeDatabase typeDatabase,
        ModuleEmissionContext? emissionContext)
    {
        if (ReferencesUnemittedType(property.SwiftTypeSpec, typeDatabase, out var unemitted))
        {
            var unemittedDetails = DescribeUnemittedReference("The property type", unemitted);
            RecordDecline(property, receiver, SkipReason.SkippedTypeReference, unemittedDetails, emissionContext);
            UnsupportedCommentEmitter.EmitMemberSkipped(
                csWriter, property.Name, BindingItemKind.Property, SkipReason.SkippedTypeReference,
                unemittedDetails, property.ParentDecl);
            return true;
        }
        if (!ReferencesAbsentAppleType(property.SwiftTypeSpec, typeDatabase, out var offending))
            return false;

        var details = $"Property type references framework type '{offending}' which is absent from the .NET binding surface; the member cannot be bound.";
        RecordDecline(property, receiver, SkipReason.AbsentFrameworkType, details, emissionContext);
        UnsupportedCommentEmitter.EmitMemberSkipped(
            csWriter, property.Name, BindingItemKind.Property, SkipReason.AbsentFrameworkType,
            details, property.ParentDecl);
        return true;
    }

    // ==================== Method Extension Emission ====================

    private static bool TryEmitMethodExtension(
        CSharpWriter csWriter,
        MethodDecl method,
        ClassDecl classDecl,
        string origCSharpType,
        string moduleLibPath,
        string wrapperLibPath,
        string currentModule,
        ITypeDatabase typeDatabase,
        ExtensionSignatureClaims emittedSignatures,
        ModuleEmissionContext? recorder,
        ILogger logger)
    {
        // Gate: skip generic methods
        if (method.IsGeneric)
            return false;

        // Gate: skip async methods (complex marshalling)
        if (method.IsAsync)
            return false;

        // Gate: skip throwing methods (complex error handling)
        if (method.Throws)
            return false;

        // Gate: skip mutating methods (value type semantics)
        if (method.IsMutating)
            return false;

        // Resolve return type
        var returnTypeSpec = method.CSSignature.Count > 0 ? method.CSSignature[0].SwiftTypeSpec : null;
        var returnCategory = ClassifyReturnType(returnTypeSpec, typeDatabase);
        if (returnCategory == null)
            return false;

        // No struct return on this route, resilient or frozen. A frozen struct comes back in
        // registers (x0+x1 for Swift.String, d0+d1 for `struct Point { Double; Double }`), which
        // this route has nothing to receive it in. A resilient struct is handed back through a
        // caller-supplied buffer, which it could in principle allocate — but the call it emits
        // reaches Swift through the real mangled symbol with an untyped receiver in the self
        // register, and pairing that with an indirect result was measured to overwrite the
        // receiver object's metadata word with a stack address: the value arrives intact and the
        // next dispatch through the receiver segmentation-faults inside Swift. The class-receiver
        // trampoline path takes that shape instead, through a generated @_cdecl entry point whose
        // result pointer is an ordinary parameter, and is tried first. The cross-module struct
        // RECEIVER path (EmitStruct below) generates its own trampolines and gates separately.
        if (returnCategory == ReturnKind.FrozenStruct || returnCategory == ReturnKind.NonFrozenStruct)
            return false;

        // A SimpleEnum return folds into ReturnKind.Primitive above, but this path calls the
        // real Swift method's mangled symbol directly under CallConvSwift with no synthesized
        // wrapper to reconstruct it through — unlike ForeignTypeExtensionEmitter, there is no
        // place to inject `.rawValue`/`init(rawValue:)`. A SimpleEnum's physical tag is assigned
        // in declaration order and is not guaranteed to match its raw value (or even be the same
        // width), so returning it bare here would be silently wrong. Decline cleanly rather than
        // emit a P/Invoke that reads the tag as if it were the raw value.
        if (returnCategory == ReturnKind.Primitive && returnTypeSpec != null &&
            TryGetSimpleEnumLowering(returnTypeSpec, typeDatabase, out _, out _, out _))
            return false;

        // Build parameter list — skip methods with unsupported param types
        var parameters = new List<(string name, string csharpType, string pinvokeExpr, TypeSpec typeSpec, bool borrowsHandle)>();
        for (int i = 1; i < method.CSSignature.Count; i++)
        {
            var arg = method.CSSignature[i];
            var paramCategory = ClassifyParameterType(arg.SwiftTypeSpec, typeDatabase);
            // FrozenStruct params route through pinned-pointer + cdecl wrappers in the
            // struct-receiver path; the class path has no fixed-pointer plumbing for
            // arbitrary param positions, so reject the kind here even though the helper
            // now classifies it.
            if (paramCategory == null || paramCategory == ParamKind.FrozenStruct)
                return false;

            var paramName = NameProvider.GetCSharpParameterName(arg);
            var csharpType = ResolveCSharpTypeName(arg.SwiftTypeSpec, typeDatabase);
            var pinvokeExpr = GetPInvokeArgExpression(paramName, paramCategory.Value);
            // A simple enum crosses as itself; a case floored above the running OS is refused first.
            if (paramCategory == ParamKind.SimpleEnum)
                pinvokeExpr = SimpleEnumCaseFloors.RequireAvailable(
                    ExtensionMarshallingHelper.SimpleEnumCaseFloorGuard(arg.SwiftTypeSpec, typeDatabase), pinvokeExpr);
            parameters.Add((paramName, csharpType, pinvokeExpr, arg.SwiftTypeSpec, PassesBorrowedHandle(paramCategory.Value)));
        }

        // Claim the C# signature — static/instance distinguishes an overload pair.
        var claimedParameterTypes = ClaimedParameterTypes(method, typeDatabase)!;
        var isStatic = method.MethodType == MethodType.Static;
        var staticPrefix = isStatic ? "static:" : "instance:";
        var methodName = emittedSignatures.ClaimMethod(method, input =>
        {
            var name = NameProvider.ToPascalCase(input);
            return (name, $"{staticPrefix}{name}({string.Join(",", claimedParameterTypes)})");
        });
        if (methodName is null)
            return false;

        var pInvokeName = $"PInvoke_{methodName}_{emittedSignatures.Count}";
        var csharpReturnType = returnCategory.Value == ReturnKind.Void || returnTypeSpec == null
            ? "void"
            : ResolveCSharpTypeName(returnTypeSpec, typeDatabase);

        // Build parameter string. The receiver is minted against the projected parameter names
        // first, so a member that spells `self` as an argument label keeps its own parameter and
        // the receiver moves aside instead of duplicating it.
        var receiverScope = BuildReceiverScope(parameters.Select(p => p.name));
        var paramParts = new List<string> { $"this {origCSharpType} {receiverScope.ReceiverName}" };
        foreach (var (name, csharpType, _, _, _) in parameters)
        {
            if (MarshallingHelpers.IsBoolType(csharpType))
                paramParts.Add($"bool {name}");
            else
                paramParts.Add($"{csharpType} {name}");
        }

        if (isStatic)
        {
            // Static methods don't get `this` parameter
            paramParts.RemoveAt(0);
        }

        csWriter.WriteLine();

        // Instance methods need `unsafe` for the `(void*)handle` cast inside `new SwiftSelf(...)`.
        var unsafeModifier = isStatic ? string.Empty : "unsafe ";

        // Emit public extension method
        csWriter.WriteLine($"public static {unsafeModifier}{csharpReturnType} {methodName}({string.Join(", ", paramParts)})");
        RecordExtensionMember(recorder, classDecl, currentModule, methodName, paramParts, method, DirectCallEntrySymbol(method, recorder), typeDatabase);
        csWriter.WriteLine("{");
        csWriter.Indent++;

        EmitMethodBody(csWriter, method, pInvokeName, parameters, receiverScope, returnCategory.Value, csharpReturnType, isStatic, classDecl.IsObjCRooted, typeDatabase);

        csWriter.Indent--;
        csWriter.WriteLine("}");

        return true;
    }

    /// <summary>
    /// Records an extension member emitted on <c>{receiver}{currentModule}Extensions</c> in the API
    /// manifest, against the native <paramref name="entrySymbol"/> its P/Invoke calls, and as the Swift
    /// <paramref name="declaration"/> it binds: keyed by its name
    /// and the types of <paramref name="publicParameters"/> (each <c>{type} {name}</c> or
    /// <c>{type} {name} = {default}</c>, as the signature declares it). It is public surface like any
    /// other member, so a later generator that stops declaring it is a removal the manifest gate sees.
    /// </summary>
    internal static void RecordExtensionMember(ModuleEmissionContext? recorder, TypeDecl receiver, string currentModule, string name,
        IEnumerable<string> publicParameters, BaseDecl declaration, string entrySymbol, ITypeDatabase typeDatabase)
    {
        if (recorder is null)
            return;
        var ownerPath = $"{receiver.Name}{currentModule}Extensions";
        var parameterTypes = publicParameters.Select(ConcreteProtocolSpecializationEmitter.DeclaredParameterType).ToList();
        recorder.RecordApiManifestEntry($"{ownerPath}.{name}({string.Join(",", parameterTypes)})", entrySymbol);
        recorder.RecordSwiftDeclarationAt(ownerPath, name, parameterTypes, declaration, typeDatabase);
    }

    /// <summary>
    /// The native symbol a direct-call extension member's P/Invoke binds for <paramref name="method"/>:
    /// the entry point <see cref="PInvokeEmitter.ComputeEntryPoint"/> gives the NativeMethods
    /// declaration emitted for it.
    /// </summary>
    private static string DirectCallEntrySymbol(MethodDecl method, ModuleEmissionContext? emissionContext) =>
        PInvokeEmitter.ComputeEntryPoint(
            method, emissionContext?.GetMethodEmissionSymbolOrMangled(method) ?? method.MangledName).Item1;

    /// <summary>
    /// Gets the self expression for P/Invoke calls under CallConvSwift.
    /// ObjC-rooted classes use .Handle (ObjC pointer), pure Swift classes use .Payload.DangerousGetHandle().
    /// The handle is wrapped in a SwiftSelf so the P/Invoke param type matches and the value
    /// lands in the swiftcc self register.
    /// </summary>
    private static string GetSelfExpression(string receiverName, bool isObjCRooted)
    {
        var handle = isObjCRooted ? LiveHandleExpressions.ObjCSelf(receiverName) : $"{receiverName}.Payload.DangerousGetHandle()";
        return $"new SwiftSelf((void*){handle})";
    }

    private static void EmitMethodBody(
        CSharpWriter csWriter,
        MethodDecl method,
        string pInvokeName,
        List<(string name, string csharpType, string pinvokeExpr, TypeSpec typeSpec, bool borrowsHandle)> parameters,
        ExtensionReceiverScope receiverScope,
        ReturnKind returnCategory,
        string csharpReturnType,
        bool isStatic,
        bool isObjCRooted,
        ITypeDatabase typeDatabase)
    {
        var nativeArgs = new List<string>();
        var bodyScope = receiverScope.BodyScope;

        // CallConvSwift parameter ordering: regular args (x0..x7), then SwiftSelf last (x20). The
        // .NET runtime routes SwiftSelf to a fixed register regardless of position, but self stays
        // last to match the convention used elsewhere in the runtime (SwiftArrayPInvokes /
        // BlittableElementBuffer P/Invokes both put `self` last).
        foreach (var (name, _, pinvokeExpr, _, _) in parameters)
        {
            nativeArgs.Add(pinvokeExpr);
        }

        if (!isStatic)
            nativeArgs.Add(GetSelfExpression(receiverScope.ReceiverName, isObjCRooted));

        // Use the method's real mangled name as the NativeMethods entry
        var nativeMethodName = GetNativeMethodName(method);
        var nativeCall = $"NativeMethods.{nativeMethodName}({string.Join(", ", nativeArgs)})";

        EmitPayloadPinnedBody(csWriter, receiverScope.ReceiverName, isStatic, isObjCRooted,
            () => EmitReturnValueMarshalling(csWriter, returnCategory, nativeCall, csharpReturnType, bodyScope, objCResultOwned: true),
            parameters.Where(p => p.borrowsHandle).Select(p => p.name));
    }

    /// <summary>
    /// Wraps body emission in a DangerousAddRef/DangerousRelease guard against the
    /// receiver's <c>Payload</c> SafeHandle, so concurrent disposal/finalization can't
    /// hand Swift a released object pointer mid-call. ObjC-rooted classes use <c>.Handle</c>
    /// (a raw NSObject pointer with separate NSObject lifetime) and need no pinning;
    /// static extensions have no instance receiver to pin.
    /// </summary>
    /// <summary>
    /// Writes <paramref name="emitBody"/>, whose native call borrows the receiver's pointer and the
    /// pointers of <paramref name="heldArguments"/>, so that each owner outlives the call: a Swift
    /// receiver's payload is pinned, and an Objective-C-rooted receiver and every borrowed argument
    /// are held until the call returns. Under a precise collector a wrapper is collectable after its
    /// last use, which reading its pointer is, and its finalizer would release the object mid-call.
    /// </summary>
    private static void EmitPayloadPinnedBody(
        CSharpWriter csWriter,
        string receiverName,
        bool isStatic,
        bool isObjCRooted,
        Action emitBody,
        IEnumerable<string>? heldArguments = null)
    {
        var pinsPayload = !isStatic && !isObjCRooted;
        var held = new List<string>();
        if (!isStatic && isObjCRooted)
            held.Add(receiverName);
        if (heldArguments is not null)
            held.AddRange(heldArguments);
        if (!pinsPayload && held.Count == 0)
        {
            emitBody();
            return;
        }

        if (pinsPayload)
        {
            csWriter.WriteLine("bool __payloadPinned = false;");
            csWriter.WriteLine($"{receiverName}.Payload.DangerousAddRef(ref __payloadPinned);");
        }
        csWriter.WriteLine("try");
        csWriter.WriteLine("{");
        csWriter.Indent++;
        emitBody();
        csWriter.Indent--;
        csWriter.WriteLine("}");
        csWriter.WriteLine("finally");
        csWriter.WriteLine("{");
        csWriter.Indent++;
        if (pinsPayload)
            csWriter.WriteLine($"if (__payloadPinned) {receiverName}.Payload.DangerousRelease();");
        LiveHandleExpressions.WriteArgumentKeepAlives(csWriter, held);
        csWriter.Indent--;
        csWriter.WriteLine("}");
    }

    // ==================== Property Extension Emission ====================

    private static bool TryEmitPropertyExtension(
        CSharpWriter csWriter,
        PropertyDecl property,
        ClassDecl classDecl,
        string origCSharpType,
        string moduleLibPath,
        string wrapperLibPath,
        string currentModule,
        ITypeDatabase typeDatabase,
        ExtensionSignatureClaims emittedSignatures,
        ModuleEmissionContext? recorder,
        ILogger logger)
    {
        // Gate: skip static properties
        if (property.IsStatic)
            return false;

        // Classify property type
        var returnCategory = ClassifyReturnType(property.SwiftTypeSpec, typeDatabase);
        if (returnCategory == null || returnCategory.Value == ReturnKind.Void)
            return false;

        // Same refusal as TryEmitMethodExtension, for the same two reasons: a frozen struct comes
        // back in registers this route cannot receive, and a resilient struct would pair an
        // indirect result with an untyped receiver in the self register — the combination measured
        // to corrupt the receiver.
        if (returnCategory.Value == ReturnKind.FrozenStruct || returnCategory.Value == ReturnKind.NonFrozenStruct)
            return false;

        // Same limitation as TryEmitMethodExtension: a SimpleEnum return has no synthesized
        // wrapper on this path to reconstruct it through `.rawValue` — decline rather than
        // return the raw physical tag as if it were the declared raw value.
        if (returnCategory.Value == ReturnKind.Primitive && property.SwiftTypeSpec != null &&
            TryGetSimpleEnumLowering(property.SwiftTypeSpec, typeDatabase, out _, out _, out _))
            return false;

        var propertyName = NameProvider.GetPropertyBaseName(property);
        if (!emittedSignatures.ClaimProperty(property, $"instance:Get{propertyName}()"))
            return false;

        var csharpType = returnCategory.Value == ReturnKind.Void || property.SwiftTypeSpec == null
            ? "void"
            : ResolveCSharpTypeName(property.SwiftTypeSpec, typeDatabase);

        // Emit getter
        var getterAccessor = property.Accessors.OfType<GetAccessorDecl>().FirstOrDefault();
        if (getterAccessor != null)
        {
            // A property getter has no Swift-authored parameters — only the receiver — so nothing
            // here can collide and the mint always returns `self`. It is still built the same way
            // as the method arm so the two cannot drift apart.
            var getterReceiver = BuildReceiverScope(null);
            var getterScope = getterReceiver.BodyScope;

            csWriter.WriteLine();
            csWriter.WriteLine($"public static unsafe {csharpType} Get{propertyName}(this {origCSharpType} {getterReceiver.ReceiverName})");
            RecordExtensionMember(recorder, classDecl, currentModule, $"Get{propertyName}", new[] { $"this {origCSharpType} {getterReceiver.ReceiverName}" }, property, DirectCallEntrySymbol(getterAccessor.Method, recorder), typeDatabase);
            csWriter.WriteLine("{");
            csWriter.Indent++;

            var nativeMethodName = GetNativeMethodName(getterAccessor.Method);
            var nativeCall = $"NativeMethods.{nativeMethodName}({GetSelfExpression(getterReceiver.ReceiverName, classDecl.IsObjCRooted)})";

            EmitPayloadPinnedBody(csWriter, getterReceiver.ReceiverName, isStatic: false, isObjCRooted: classDecl.IsObjCRooted,
                () => EmitReturnValueMarshalling(csWriter, returnCategory.Value, nativeCall, csharpType, getterScope, objCResultOwned: true));

            csWriter.Indent--;
            csWriter.WriteLine("}");
        }

        // Emit setter (primitives only)
        var setterAccessor = property.Accessors.OfType<SetAccessorDecl>().FirstOrDefault();
        if (setterAccessor != null && returnCategory.Value == ReturnKind.Primitive)
        {
            var setParamType = MarshallingHelpers.IsBoolType(csharpType) ? "bool" : csharpType;
            emittedSignatures.Reserve($"instance:Set{propertyName}({setParamType})", property);
            // The setter's one parameter is the synthesized `value`; the receiver mints against it
            // exactly as the method arm mints against a member's projected parameter names.
            var setterReceiver = BuildReceiverScope(new[] { SetterValueParameterName });

            csWriter.WriteLine();
            csWriter.WriteLine($"public static unsafe void Set{propertyName}(this {origCSharpType} {setterReceiver.ReceiverName}, {setParamType} {SetterValueParameterName})");
            RecordExtensionMember(recorder, classDecl, currentModule, $"Set{propertyName}",
                new[] { $"this {origCSharpType} {setterReceiver.ReceiverName}", $"{setParamType} {SetterValueParameterName}" }, property,
                DirectCallEntrySymbol(setterAccessor.Method, recorder), typeDatabase);
            csWriter.WriteLine("{");
            csWriter.Indent++;

            var nativeMethodName = GetNativeMethodName(setterAccessor.Method);
            EmitPayloadPinnedBody(csWriter, setterReceiver.ReceiverName, isStatic: false, isObjCRooted: classDecl.IsObjCRooted,
                () => csWriter.WriteLine($"NativeMethods.{nativeMethodName}({SetterValueParameterName}, {GetSelfExpression(setterReceiver.ReceiverName, classDecl.IsObjCRooted)});"));

            csWriter.Indent--;
            csWriter.WriteLine("}");
        }

        return true;
    }

    // ==================== P/Invoke Emission ====================

    private static void EmitMethodNativeMethod(
        CSharpWriter csWriter,
        MethodDecl method,
        ClassDecl classDecl,
        string moduleLibPath,
        string wrapperLibPath,
        ITypeDatabase typeDatabase,
        ModuleEmissionContext? emissionContext,
        ILogger logger)
    {
        if (method.IsGeneric || method.IsAsync || method.Throws || method.IsMutating || method.IsAccessor)
            return;

        var returnTypeSpec = method.CSSignature.Count > 0 ? method.CSSignature[0].SwiftTypeSpec : null;
        var returnCategory = ClassifyReturnType(returnTypeSpec, typeDatabase);
        if (returnCategory == null)
            return;

        // Struct returns — resilient or frozen — are refused by TryEmitMethodExtension, so there is
        // no caller for one here. Mirroring the refusal is what keeps that true: a type with any
        // other emittable member reaches this block, and without the mirror the refused member
        // still contributes a P/Invoke declaration nothing calls.
        if (returnCategory.Value == ReturnKind.FrozenStruct || returnCategory.Value == ReturnKind.NonFrozenStruct)
            return;

        // Build P/Invoke parameters — skip if any param is unsupported.
        // CallConvSwift ordering: regular args, then SwiftSelf last. See EmitMethodBody for the
        // matching call-site ordering and the rationale.
        var pinvokeParams = new List<string>();

        for (int i = 1; i < method.CSSignature.Count; i++)
        {
            var arg = method.CSSignature[i];
            var paramCategory = ClassifyParameterType(arg.SwiftTypeSpec, typeDatabase);
            if (paramCategory == null || paramCategory == ParamKind.FrozenStruct)
                return;

            var paramName = NameProvider.GetCSharpParameterName(arg);
            var pinvokeType = ResolvePInvokeParamType(arg.SwiftTypeSpec, paramCategory.Value, typeDatabase);
            if (arg.SwiftTypeSpec is NamedTypeSpec namedType && namedType.Name == "Swift.Bool")
                pinvokeParams.Add($"{MarshallingHelpers.BoolPInvokeParamAttribute} bool {paramName}");
            else
                pinvokeParams.Add($"{pinvokeType} {paramName}");
        }

        // Self parameter (instance methods use SwiftSelf — last for CallConvSwift)
        bool isStatic = method.MethodType == MethodType.Static;
        if (!isStatic)
            pinvokeParams.Add("SwiftSelf self_");

        var (entryPoint, needsWrapperLib) = PInvokeEmitter.ComputeEntryPoint(
            method, emissionContext?.GetMethodEmissionSymbolOrMangled(method) ?? method.MangledName);
        var libPath = needsWrapperLib && typeDatabase.AsyncLibraryName != null
            ? typeDatabase.AsyncLibraryName
            : moduleLibPath;

        var pinvokeReturnType = ExtensionMarshallingHelper.ResolvePInvokeReturnType(
            returnTypeSpec, returnCategory.Value, typeDatabase, usesIndirectResult: false);

        var nativeMethodName = GetNativeMethodName(method);

        // Cross-module extension P/Invokes always use CallConvSwift because both paths
        // use swiftcc: direct Swift symbols inherently use swiftcc, and wrapper library
        // functions use @_silgen_name (which preserves swiftcc, unlike @_cdecl).
        // SwiftSelf and SwiftIndirectResult only map to correct registers under swiftcc.
        var methodCallingConvention = PInvokeCallingConvention.Swift;

        PInvokeEmitHelper.EmitDeclaration(csWriter, new PInvokeEmissionInfo
        {
            LibraryPath = libPath,
            EntryPoint = entryPoint,
            MethodName = nativeMethodName,
            ReturnType = pinvokeReturnType,
            ParametersString = string.Join(", ", pinvokeParams),
            CallingConvention = methodCallingConvention,
            Visibility = PInvokeVisibility.Internal,
            EmissionContext = emissionContext
        });
        csWriter.WriteLine();
    }

    private static void EmitPropertyNativeMethods(
        CSharpWriter csWriter,
        PropertyDecl property,
        ClassDecl classDecl,
        string moduleLibPath,
        string wrapperLibPath,
        ITypeDatabase typeDatabase,
        ModuleEmissionContext? emissionContext,
        ILogger logger)
    {
        if (property.IsStatic)
            return;

        var returnCategory = ClassifyReturnType(property.SwiftTypeSpec, typeDatabase);
        if (returnCategory == null || returnCategory.Value == ReturnKind.Void)
            return;
        // Struct returns of either shape are refused by TryEmitPropertyExtension; mirror that here
        // so a refused accessor on a type with other emittable members leaves no orphan P/Invoke.
        if (returnCategory.Value == ReturnKind.FrozenStruct || returnCategory.Value == ReturnKind.NonFrozenStruct)
            return;

        // Getter P/Invoke
        var getterAccessor = property.Accessors.OfType<GetAccessorDecl>().FirstOrDefault();
        if (getterAccessor != null)
        {
            var method = getterAccessor.Method;
            var pinvokeParams = new List<string> { "SwiftSelf self_" };

            var (entryPoint, needsWrapperLib) = PInvokeEmitter.ComputeEntryPoint(
                method, emissionContext?.GetMethodEmissionSymbolOrMangled(method) ?? method.MangledName);
            var libPath = needsWrapperLib && typeDatabase.AsyncLibraryName != null
                ? typeDatabase.AsyncLibraryName
                : moduleLibPath;

            var pinvokeReturnType = ExtensionMarshallingHelper.ResolvePInvokeReturnType(
                property.SwiftTypeSpec, returnCategory.Value, typeDatabase, usesIndirectResult: false);

            var nativeMethodName = GetNativeMethodName(method);

            // Cross-module extension P/Invokes always use CallConvSwift — see method emission comment.
            var callingConvention = PInvokeCallingConvention.Swift;

            PInvokeEmitHelper.EmitDeclaration(csWriter, new PInvokeEmissionInfo
            {
                LibraryPath = libPath,
                EntryPoint = entryPoint,
                MethodName = nativeMethodName,
                ReturnType = pinvokeReturnType,
                ParametersString = string.Join(", ", pinvokeParams),
                CallingConvention = callingConvention,
                Visibility = PInvokeVisibility.Internal,
                EmissionContext = emissionContext
            });
            csWriter.WriteLine();
        }

        // Setter P/Invoke (primitives only)
        var setterAccessor = property.Accessors.OfType<SetAccessorDecl>().FirstOrDefault();
        if (setterAccessor != null && returnCategory.Value == ReturnKind.Primitive)
        {
            var method = setterAccessor.Method;
            var pinvokeParams = new List<string>();

            var pinvokeType = ResolvePInvokeParamType(property.SwiftTypeSpec, ParamKind.Primitive, typeDatabase);
            if (property.SwiftTypeSpec is NamedTypeSpec namedType && namedType.Name == "Swift.Bool")
                pinvokeParams.Add($"{MarshallingHelpers.BoolPInvokeParamAttribute} bool value");
            else
                pinvokeParams.Add($"{pinvokeType} value");

            pinvokeParams.Add("SwiftSelf self_");

            var (entryPoint, needsWrapperLib) = PInvokeEmitter.ComputeEntryPoint(
                method, emissionContext?.GetMethodEmissionSymbolOrMangled(method) ?? method.MangledName);
            var libPath = needsWrapperLib && typeDatabase.AsyncLibraryName != null
                ? typeDatabase.AsyncLibraryName
                : moduleLibPath;

            var nativeMethodName = GetNativeMethodName(method);

            // Cross-module extension P/Invokes always use CallConvSwift — see method emission comment.
            var setterCallingConvention = PInvokeCallingConvention.Swift;

            PInvokeEmitHelper.EmitDeclaration(csWriter, new PInvokeEmissionInfo
            {
                LibraryPath = libPath,
                EntryPoint = entryPoint,
                MethodName = nativeMethodName,
                ReturnType = "void",
                ParametersString = string.Join(", ", pinvokeParams),
                CallingConvention = setterCallingConvention,
                Visibility = PInvokeVisibility.Internal,
                EmissionContext = emissionContext
            });
            csWriter.WriteLine();
        }
    }

    // ==================== Type Classification (delegated to ExtensionMarshallingHelper) ====================

    // ==================== Type Resolution (delegated to ExtensionMarshallingHelper) ====================

    private static string ResolveOriginalTypeCSharpName(ClassDecl classDecl, ITypeDatabase typeDatabase, NamespacePatternResolver resolver)
    {
        // Try TypeDatabase lookup first
        if (typeDatabase.TryGetTypeRecord(classDecl.SwiftTypeName, out var typeRecord))
            return typeRecord.CSharpTypeName.FullyQualifiedName;

        // Fallback: use namespace resolver for the original module
        return $"{resolver.ResolveNamespace(classDecl.SwiftTypeName.Module)}.{classDecl.Name}";
    }

    private static string GetNativeMethodName(MethodDecl method)
    {
        return NameProvider.GetPInvokeName(method);
    }

}
