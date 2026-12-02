// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace BindingsGeneration
{
    /// <summary>
    /// Handles the emission of Swift operator declarations as C# operator overloads.
    /// </summary>
    public class OperatorHandler
    {
        private readonly ILogger _logger;

        /// <summary>
        /// Mapping of Swift operator symbols to C# operator symbols.
        /// </summary>
        private static readonly Dictionary<string, string> _csharpOperators = new()
        {
            // Binary arithmetic
            { "+", "+" },
            { "-", "-" },
            { "*", "*" },
            { "/", "/" },
            { "%", "%" },
            // Comparison
            { "==", "==" },
            { "!=", "!=" },
            { "<", "<" },
            { ">", ">" },
            { "<=", "<=" },
            { ">=", ">=" },
            // Bitwise
            { "&", "&" },
            { "|", "|" },
            { "^", "^" },
            { "<<", "<<" },
            { ">>", ">>" },
            // Unary
            { "!", "!" },
            { "~", "~" }
        };

        /// <summary>
        /// Mapping of Swift operators to C# method names used for PInvoke.
        /// </summary>
        private static readonly Dictionary<string, string> _pinvokeMethodNames = new()
        {
            { "+", "op_Addition" },
            { "-", "op_Subtraction" },
            { "*", "op_Multiply" },
            { "/", "op_Division" },
            { "%", "op_Modulus" },
            { "==", "op_Equality" },
            { "!=", "op_Inequality" },
            { "<", "op_LessThan" },
            { ">", "op_GreaterThan" },
            { "<=", "op_LessThanOrEqual" },
            { ">=", "op_GreaterThanOrEqual" },
            { "&", "op_BitwiseAnd" },
            { "|", "op_BitwiseOr" },
            { "^", "op_ExclusiveOr" },
            { "<<", "op_LeftShift" },
            { ">>", "op_RightShift" },
            { "!", "op_LogicalNot" },
            { "~", "op_OnesComplement" }
        };

        /// <summary>
        /// Operators that require paired operators in C#.
        /// Key is the operator that might be defined, value is the paired operator that must also exist.
        /// </summary>
        private static readonly Dictionary<string, string> _requiredPairs = new()
        {
            { "==", "!=" },
            { "!=", "==" },
            { "<", ">" },
            { ">", "<" },
            { "<=", ">=" },
            { ">=", "<=" }
        };

        public OperatorHandler(ILogger logger)
        {
            _logger = logger;
        }

        /// <summary>
        /// Checks if the given Swift operator symbol is supported for C# emission.
        /// </summary>
        /// <param name="symbol">The Swift operator symbol.</param>
        /// <returns>True if the operator is supported.</returns>
        public static bool IsSupportedOperator(string symbol) => _csharpOperators.ContainsKey(symbol);

        /// <summary>
        /// Gets the C# operator symbol for a Swift operator symbol.
        /// </summary>
        /// <param name="symbol">The Swift operator symbol.</param>
        /// <returns>The C# operator symbol, or null if not supported.</returns>
        public static string? GetCSharpOperator(string symbol) =>
            _csharpOperators.TryGetValue(symbol, out var csOp) ? csOp : null;

        /// <summary>
        /// Gets the PInvoke method name for an operator.
        /// </summary>
        /// <param name="symbol">The operator symbol.</param>
        /// <returns>The PInvoke method name.</returns>
        public static string GetPInvokeMethodName(string symbol) =>
            _pinvokeMethodNames.TryGetValue(symbol, out var name)
                ? $"PInvoke_{name}"
                : $"PInvoke_op_{new string(symbol.Where(c => char.IsLetterOrDigit(c) || c == '_').ToArray())}";

        /// <summary>
        /// Gets the PInvoke method name for an operator declaration. A unary <c>+</c> or <c>-</c> takes
        /// C#'s unary operator name (<c>op_UnaryPlus</c>, <c>op_UnaryNegation</c>), so a type declaring
        /// both the binary and the prefix form of one symbol binds two distinctly named entry points:
        /// with one name, two P/Invokes of the same arity could only be told apart by their parameter
        /// types, and the report's call reader, which resolves a call by name and argument count,
        /// could not tell which Swift function an operator reaches.
        /// </summary>
        public static string GetPInvokeMethodName(OperatorDecl operatorDecl) =>
            operatorDecl.Kind == OperatorKind.Unary && _unaryPInvokeMethodNames.TryGetValue(operatorDecl.OperatorSymbol, out var name)
                ? $"PInvoke_{name}"
                : GetPInvokeMethodName(operatorDecl.OperatorSymbol);

        /// <summary>
        /// The C# names of the unary forms of symbols that are also binary operators.
        /// </summary>
        private static readonly Dictionary<string, string> _unaryPInvokeMethodNames = new()
        {
            { "+", "op_UnaryPlus" },
            { "-", "op_UnaryNegation" },
        };

        /// <summary>
        /// Gets the paired operator that is required for C# if the given operator is defined.
        /// </summary>
        /// <param name="symbol">The operator symbol.</param>
        /// <returns>The paired operator symbol, or null if no pair is required.</returns>
        public static string? GetRequiredPairedOperator(string symbol) =>
            _requiredPairs.TryGetValue(symbol, out var pair) ? pair : null;

        /// <summary>
        /// Emits a C# operator overload for the given operator declaration.
        /// </summary>
        /// <param name="csWriter">The C# code writer.</param>
        /// <param name="operatorDecl">The operator declaration.</param>
        /// <param name="typeDatabase">The type database.</param>
        /// <param name="pinvokeHelperContext">Optional P/Invoke helper context for generic types.</param>
        /// <param name="swiftWriter">Optional Swift writer for generating @_cdecl wrappers (xcframework mode).</param>
        /// <param name="emissionContext">Optional emission context for dedup tracking.</param>
        public bool EmitOperator(CSharpWriter csWriter, OperatorDecl operatorDecl, ITypeDatabase typeDatabase, PInvokeHelperContext? pinvokeHelperContext = null,
            SwiftWriter? swiftWriter = null, ModuleEmissionContext? emissionContext = null)
        {
            // Gate 0: operators never reach MemberValidationPipeline — this bool return is their only
            // refusal channel — so a poisoned operator is denied here or not at all.
            if (EmitterFaultGate.IsDenied(DeclIdFactory.ForOperator(operatorDecl), out var poisonDetails))
            {
                ReportCollector.RecordMemberSkipped(operatorDecl, SkipReason.EmitterFault, poisonDetails);
                return false;
            }

            var symbol = operatorDecl.OperatorSymbol;
            if (!IsSupportedOperator(symbol))
            {
                _logger.LogWarning($"Operator '{symbol}' is not supported for C# emission.");
                ReportCollector.RecordMemberSkipped(operatorDecl, SkipReason.UnsupportedType, "Operator symbol is not supported for C# emission.");
                return false;
            }

            var methodDecl = operatorDecl.UnderlyingMethod;
            var parentDecl = operatorDecl.ParentDecl as TypeDecl;
            if (parentDecl == null)
            {
                _logger.LogWarning($"Operator '{symbol}' has no valid parent type declaration.");
                ReportCollector.RecordMemberSkipped(operatorDecl, SkipReason.UnsupportedType, "Operator has no valid containing type.");
                return false;
            }

            var moduleDecl = operatorDecl.ModuleDecl;
            if (moduleDecl == null)
            {
                _logger.LogWarning($"Operator '{symbol}' has no module declaration.");
                ReportCollector.RecordMemberSkipped(operatorDecl, SkipReason.UnsupportedType, "Operator has no module declaration.");
                return false;
            }

            // Public operator on a @usableFromInline internal parent type. Dropped at
            // emission for EVERY parent kind, and that is correct, not over-broad — the
            // two parent kinds reach the same outcome for different reasons:
            //   * Frozen struct (ShouldEmitOperatorWrapper would return true below): the
            //     operator must be a @_cdecl wrapper — a direct CallConvSwift P/Invoke
            //     for a static operator function segfaults ILC on NativeAOT — and that
            //     wrapper body reconstructs the operands by naming the parent type,
            //     which the separate wrapper-compilation module cannot reference. No
            //     CallConvSwift fallback exists (arm 2b in WrapperValidation keeps only
            //     sync method/ctor/property/subscript, never operators), so the broken
            //     wrapper would emit-then-strip.
            //   * Class / non-frozen struct (no @_cdecl wrapper emitted): the operator
            //     is unreachable dead surface. A @usableFromInline internal type is not
            //     constructible from C# (its init's effective access is internal however
            //     it is declared), and a static C# operator cannot satisfy a protocol /
            //     interface requirement the way an arm-2b sync member can — so unlike a
            //     kept sync member it serves no dispatch purpose. Keeping it would add an
            //     uncallable operator bound to a direct CallConvSwift P/Invoke against an
            //     effective-internal symbol; dropping it is strictly cleaner.
            // Drop here, at emission, before the wrapper-decision below. Mirrors the
            // ParentModuleInternalNoFallback drop for async/closure methods in
            // MemberValidationPipeline.ValidateMethodEmission. Reference-safe:
            // ValidateAndEmitPairs only synthesizes a paired operator (e.g. !=) from
            // operators actually emitted, so a dropped operator synthesizes no partner.
            if (parentDecl.IsModuleInternal)
            {
                _logger.LogInformation($"Operator '{symbol}' on @usableFromInline internal parent '{parentDecl.Name}' dropped at emission: an internal-parent operator is either a parent-naming @_cdecl wrapper with no CallConvSwift fallback (frozen struct) or unreachable dead surface (class / non-frozen struct).");
                ReportCollector.RecordMemberSkipped(operatorDecl, SkipReason.ParentModuleInternalNoFallback,
                    "Public operator on a @usableFromInline internal parent type: a frozen-struct operator needs a @_cdecl wrapper that names the internal parent (no CallConvSwift fallback — a static-operator P/Invoke crashes ILC on NativeAOT), and a class / non-frozen-struct operator is unreachable (the internal parent is not constructible from C# and a static operator cannot satisfy a protocol requirement), so the operator is dropped either way.");
                return false;
            }

            // Determine if the containing type is a C# reference type (class) for null guard emission.
            // Reference types: ClassDecl, EnumDecl, non-frozen structs, frozen structs projected as classes.
            bool isReferenceType = parentDecl is ClassDecl || parentDecl is EnumDecl ||
                (parentDecl is StructDecl sd && (!sd.IsFrozen ||
                (typeDatabase.TryGetTypeRecord(sd.SwiftTypeName, out var structRecord) &&
                 MarshallingHelpers.IsFrozenStructProjectedAsClass(structRecord!))));

            // Create a MethodEnvironment for signature handling, passing the P/Invoke helper context
            var methodEnv = new MethodEnvironment(methodDecl, typeDatabase, pinvokeHelperContext: pinvokeHelperContext);

            // Async closure bridge eligibility — same contract as the ordinary method path.
            // The (context, startFunc) P/Invoke pair only has a matching Swift adapter when the
            // containing member became an async @_cdecl method wrapper, which an operator never
            // is. Without it the closure degrades to the unsupported-type placeholder in the
            // P/INVOKE signature only — the wrapper signature still projects a real delegate
            // type, so the ContainsPlaceholder check below cannot see it. Must run before the
            // Swift wrapper is emitted so a doomed operator leaves no orphan @_cdecl behind.
            if (WrapperValidation.HasUnbridgeableAsyncThrowingClosure(methodEnv))
            {
                ReportCollector.RecordMemberSkipped(operatorDecl, SkipReason.UnsupportedSignature, "Async closure parameter cannot be bridged (non-baseline shape, or the containing member is not a @_cdecl async wrapper).");
                return false;
            }

            // Everything from here on writes into the C# buffer and (for a @_cdecl operator) the
            // Swift wrapper buffer, so it is emitted speculatively: the P/Invoke builder can still
            // throw UnbridgeableAsyncClosureException from inside the signature/emission calls
            // below, and without a transaction that would leave a half-written operator plus an
            // orphan @_cdecl block behind. The constructor and ordinary-method paths already run
            // under this exact protection; the operator path is the same shape and gets it too.
            var operatorTransaction = MemberEmissionTransaction.Begin(csWriter, swiftWriter, emissionContext, methodEnv);

            // Captured so a skip can undo the wrapper promotion, not just the buffered text. Every
            // exit AFTER the Swift wrapper may have been written goes through RollbackOperator: a
            // skipping operator that leaves an orphan @_cdecl block in the Swift buffer produces a
            // wrapper function nothing calls, and one that leaves the decl's promoted symbol and
            // UsesWrapperLibrary set hands every later reader (post-processors, wrapper-eligibility
            // predicates) the state of an emission that did not happen.
            var savedEmissionSymbol = methodEnv.EmissionSymbol;
            var savedUsesWrapperLibrary = methodDecl.UsesWrapperLibrary;
            var savedWrapperStrategy = methodDecl.WrapperStrategy;
            // The native thunk is appended to the module's assembly, which the transaction does not
            // cover; a skip after the thunk was written truncates it back so no orphan thunk ships.
            int savedAssemblyLength = emissionContext?.AssemblyBuilder.Length ?? 0;
            int savedX64AssemblyLength = emissionContext?.X64AssemblyBuilder.Length ?? 0;

            void RollbackOperator()
            {
                operatorTransaction.Rollback();
                methodEnv.PromoteSymbol(savedEmissionSymbol);
                methodDecl.UsesWrapperLibrary = savedUsesWrapperLibrary;
                methodDecl.WrapperStrategy = savedWrapperStrategy;
                if (emissionContext != null)
                {
                    emissionContext.AssemblyBuilder.Length = savedAssemblyLength;
                    emissionContext.X64AssemblyBuilder.Length = savedX64AssemblyLength;
                }
            }

            try
            {
                // Check if this operator should use a @_cdecl wrapper.
                // Needed when struct has non-blittable fields (Bool), float/double fields, or is > 16 bytes.
                bool usesCdeclWrapper = ShouldEmitOperatorWrapper(operatorDecl, typeDatabase, swiftWriter, methodEnv);
                if (usesCdeclWrapper && !OperatorWrapperCarriesSignature(operatorDecl, parentDecl))
                {
                    _logger.LogWarning($"Operator '{symbol}' takes an operand other than its parent type or returns a generic type; the @_cdecl operator wrapper cannot carry it — skipping.");
                    ReportCollector.RecordMemberSkipped(operatorDecl, SkipReason.UnsupportedSignature,
                        "The @_cdecl operator wrapper reads every operand as the parent type and names the result without its generic arguments, so an operand of another type, or a generic result such as an Optional, cannot cross it.");
                    RollbackOperator();
                    return false;
                }
                if (usesCdeclWrapper && swiftWriter != null && emissionContext != null)
                {
                    var cdeclSymbol = EmitOperatorSwiftWrapper(swiftWriter, operatorDecl, parentDecl, emissionContext);
                    if (cdeclSymbol != null)
                    {
                        methodEnv.PromoteSymbol(cdeclSymbol);
                        methodDecl.UsesWrapperLibrary = true;
                    }
                    else
                    {
                        usesCdeclWrapper = false;
                    }
                }

                // Before the signature is built: the route decides its convention and parameters.
                if (!usesCdeclWrapper && emissionContext != null)
                    TryRouteClassOperatorThroughNativeThunk(parentDecl, methodEnv, emissionContext);

                // A typed throw leaves the raw error value in the error register, not a boxed
                // `any Error`; only a Swift frame that catches and re-boxes it can hand it to the
                // error helpers. The native thunk declines typed throws for that reason, and an
                // operator off the @_cdecl wrapper has no such frame, so the call would compile and
                // then read the raw value as an error box on the first throw.
                if (!usesCdeclWrapper && methodDecl.HasTypedThrows)
                {
                    _logger.LogWarning($"Operator '{symbol}' uses typed throws, which needs a @_cdecl wrapper to box its error — skipping.");
                    ReportCollector.RecordMemberSkipped(operatorDecl, SkipReason.UnsupportedSignature,
                        "Typed-throws operator: the error register holds the raw typed value, which only a @_cdecl wrapper can box, and this operator's parent has no operator wrapper.");
                    RollbackOperator();
                    return false;
                }

                // A direct Swift-convention call moves some values other than as their C# type
                // suggests (DirectSwiftCallLowering): a non-frozen or inout simple enum operand by the
                // address of a buffer the ordinary body stages, a one-case frozen enum result as
                // nothing, and an opaque existential (`Any`) result through the indirect-result
                // register as an owned container. The operator body stages no such buffer and reads
                // its result as the C# type, so it would name an undeclared local or read the wrong
                // value.
                if (!usesCdeclWrapper && DirectOperatorShapeTheBodyCannotCarry(methodEnv) is { } directShape)
                {
                    _logger.LogWarning($"Operator '{symbol}' {directShape} on a direct Swift-convention call, which the operator body does not stage — skipping.");
                    ReportCollector.RecordMemberSkipped(operatorDecl, SkipReason.NonBlittableCallConvSwift,
                        $"The operator {directShape}, which a direct Swift-convention call moves through memory or not at all, and its parent has no operator wrapper.");
                    RollbackOperator();
                    return false;
                }

                // A resilient platform value (Date, UUID, URLError.Code) projected onto a by-value
                // carrier: Swift passes and returns it through memory, and an operator off the
                // @_cdecl wrapper has no frame to move it there, so the call would hand Swift the
                // value where it reads an address.
                if (!usesCdeclWrapper && methodDecl.CSSignature.Any(a => WrapperValidation.IsValueCarriedResilientPlatformValue(a.SwiftTypeSpec, typeDatabase)))
                {
                    _logger.LogWarning($"Operator '{symbol}' passes a resilient platform value by value with no @_cdecl wrapper — skipping.");
                    ReportCollector.RecordMemberSkipped(operatorDecl, SkipReason.NonBlittableCallConvSwift,
                        "The operator passes or returns a platform value type the SDK declares resilient, which Swift moves through memory, and its parent has no operator wrapper to do that.");
                    RollbackOperator();
                    return false;
                }

                // An Optional wider than one word (Int?, Double?, String?) takes a by-value carrier
                // on a direct call, and only the ordinary member emitter converts to and from it.
                // The operator body passes the operand and returns the result as they are, so the
                // call does not compile, and the error cannot be pinned on the operator, so it
                // would fail the whole module.
                if (!usesCdeclWrapper && methodDecl.CSSignature.Any(a => DirectOptionalAbi.ExceedsDirectSlot(a.SwiftTypeSpec, typeDatabase, parentDecl)))
                {
                    _logger.LogWarning($"Operator '{symbol}' passes or returns an Optional wider than one word with no @_cdecl wrapper — skipping.");
                    ReportCollector.RecordMemberSkipped(operatorDecl, SkipReason.NonBlittableCallConvSwift,
                        "The operator passes or returns an Optional wider than one machine word, which a direct call carries in a by-value carrier the operator body does not convert, and its parent has no operator wrapper.");
                    RollbackOperator();
                    return false;
                }

                var signatureHandler = new SignatureHandler(methodEnv);

                // Check if signature is supported
                if (signatureHandler.GetWrapperSignature().ContainsPlaceholder)
                {
                    _logger.LogWarning($"Operator {symbol} has unsupported signature: ({signatureHandler.GetWrapperSignature().ParametersString()}) -> {signatureHandler.GetWrapperSignature().ReturnType}");
                    ReportCollector.RecordMemberSkipped(operatorDecl, SkipReason.UnsupportedSignature, "Operator signature contains unsupported placeholder type.");
                    RollbackOperator();
                    return false;
                }

                // Bug #4: C# operators cannot have generic type parameters. If any operand is a bare
                // generic type parameter (e.g., shift operators with generic second operand), skip.
                if (methodDecl.CSSignature.Skip(1).Any(arg => arg.IsGeneric))
                {
                    _logger.LogWarning($"Operator '{symbol}' has generic type parameter operand — C# operators cannot be generic.");
                    ReportCollector.RecordMemberSkipped(operatorDecl, SkipReason.UnsupportedSignature, "C# operators cannot have generic type parameters.");
                    RollbackOperator();
                    return false;
                }

                // An ObjC-bridgeable container (`[URL]`, `[URL]?`) fits its slot, but a direct call
                // renders it as the Objective-C collection where Swift passes and returns its own array
                // storage: the result would be read as an NSArray Swift never made. The ordinary
                // member refuses the same shape through the same oracle. Asked after the placeholder
                // and generic-operand checks: the oracle reads every slot's type record, which
                // neither shape has.
                if (!usesCdeclWrapper && WrapperValidation.HasForeignObjectRenderedDirectDispatch(methodEnv))
                {
                    _logger.LogWarning($"Operator '{symbol}' passes or returns an ObjC-bridgeable container with no @_cdecl wrapper — skipping.");
                    ReportCollector.RecordMemberSkipped(operatorDecl, SkipReason.NonBlittableCallConvSwift,
                        "The operator passes or returns a collection of Objective-C-bridgeable elements, which a direct call renders as the Objective-C collection where Swift reads its own array storage, and its parent has no operator wrapper.");
                    RollbackOperator();
                    return false;
                }

                // Check if the P/Invoke signature references marshalling variables (e.g., arg0Buffer, T0Metadata)
                // that the operator wrapper scope doesn't declare. This happens for generic-type operators
                // where the P/Invoke builder renames operands for buffer marshalling we don't emit.
                if (pinvokeHelperContext != null)
                {
                    var pInvokeSig = signatureHandler.GetPInvokeSignature();
                    var wrapperSig = signatureHandler.GetWrapperSignature();
                    bool requiresIndirectResult = MarshallingHelpers.MethodRequiresIndirectResult(methodEnv);
                    var availableNames = new HashSet<string>(wrapperSig.Parameters.Select(p => p.Name));
                    if (requiresIndirectResult)
                        availableNames.Add(methodEnv.SyntheticLocals.SwiftIndirectResult);
                    // A parameter that carries its own call expression (the class metatype self)
                    // references no local, so it needs nothing declared in the operator body.
                    bool hasUndeclaredRefs = pInvokeSig.Parameters.Any(p =>
                        p.CallExpression is null && !availableNames.Contains(p.Name));
                    if (hasUndeclaredRefs)
                    {
                        _logger.LogWarning($"Operator '{symbol}' on generic type requires buffer marshalling preamble — skipping.");
                        ReportCollector.RecordMemberSkipped(operatorDecl,
                            SkipReason.UnsupportedSignature, "Operator on generic type requires buffer marshalling.");
                        RollbackOperator();
                        return false;
                    }
                }

                // A non-generic operator body that calls Swift itself hands every operand the P/Invoke
                // reads through a converted local (an Optional object operand's `{name}Buffer`) to the
                // ordinary member's own parameter conversion, so it declares exactly the local an
                // ordinary member with the same operand would. An operand that conversion cannot
                // carry is refused here rather than shipped as a call naming a local nothing declares,
                // which fails the whole module's compile.
                IReadOnlyList<ArgumentDecl> convertedOperands = Array.Empty<ArgumentDecl>();
                if (pinvokeHelperContext == null && !usesCdeclWrapper)
                {
                    var unconvertible = FindOperandsNeedingConversion(methodEnv, signatureHandler, out convertedOperands);
                    if (unconvertible != null)
                    {
                        _logger.LogWarning($"Operator '{symbol}' passes '{unconvertible}', which no operand conversion declares — skipping.");
                        ReportCollector.RecordMemberSkipped(operatorDecl, SkipReason.UnsupportedSignature,
                            $"The operator's call reads '{unconvertible}', a converted local the operator body declares only for an Optional object operand.");
                        RollbackOperator();
                        return false;
                    }
                }

                // Get type name with generics for proper operator parameter types (fixes CS0563, CS0305)
                // Use resolved name from TypeDatabase to account for nested type renames
                var resolvedSimpleName = parentDecl.Name;
                if (typeDatabase.TryGetTypeRecord(parentDecl.SwiftTypeName, out var parentRecord))
                {
                    var name = parentRecord.CSharpTypeName.Name;
                    var lastDot = name.LastIndexOf('.');
                    resolvedSimpleName = lastDot >= 0 ? name.Substring(lastDot + 1) : name;
                }
                var typeNameWithGenerics = $"{resolvedSimpleName}{GenericTypeEmitter.GetGenericParameterList(parentDecl)}";

                // A body that calls the Swift symbol (directly or through the ownership-transparent
                // native thunk) owes the callee what an ordinary member's body does: a +1 for every
                // operand it consumes, and an error check before the result is read. Both come from
                // the ordinary member emitter, so the operator cannot model either differently. The
                // @_cdecl operator wrapper is a Swift frame that borrows and handles both itself.
                var callSite = !usesCdeclWrapper && WrapperEmitter.CallSiteNeedsOwnershipOrErrorHalves(methodEnv)
                    ? new WrapperEmitter(methodEnv, signatureHandler, fallbackInfo: null, emissionContext)
                    : null;

                // The operand conversions and the Optional-object return come from the ordinary member
                // emitter too, for the same reason: a method with the same parameter or return type
                // already converts it, and a second rendering here would be free to differ. The
                // call-site emitter is reused when there is one, so a hand-over a conversion registers
                // is completed by the same epilogue that completes the others.
                bool returnViaProjection = !usesCdeclWrapper && ReturnsOptionalReadByProjection(methodEnv);
                var marshaller = convertedOperands.Count > 0 || returnViaProjection
                    ? callSite ?? new WrapperEmitter(methodEnv, signatureHandler, fallbackInfo: null, emissionContext)
                    : null;
                var operatorMarshalling = new OperatorMarshalling(marshaller, convertedOperands, returnViaProjection);

                // Emit the operator wrapper and PInvoke
                if (!EmitOperatorWrapper(csWriter, operatorDecl, signatureHandler, resolvedSimpleName, typeNameWithGenerics, pinvokeHelperContext, isReferenceType, methodEnv, usesCdeclWrapper, callSite, operatorMarshalling))
                {
                    _logger.LogWarning($"Operator '{symbol}' has an operand the ordinary parameter conversion cannot carry within an operator body — skipping.");
                    ReportCollector.RecordMemberSkipped(operatorDecl, SkipReason.UnsupportedSignature,
                        "An operand's conversion needs a step after the call (a keep-alive, an in-convention cleanup or a writeback) that an operator body does not run.");
                    RollbackOperator();
                    return false;
                }
                EmitOperatorPInvoke(csWriter, operatorDecl, methodEnv, signatureHandler, typeDatabase, pinvokeHelperContext, usesCdeclWrapper, emissionContext);
                // Last, after every step that can still refuse the operator: the error helpers are
                // deduplicated per type, so they must not be claimed by an operator that rolls back.
                callSite?.EmitCallSiteMemberDeclarations(csWriter);
                ReportCollector.RecordMemberEmitted(operatorDecl);
                csWriter.WriteLine();
                return true;
            }
            catch (UnbridgeableAsyncClosureException ex)
            {
                // Backstop for the async-closure gate above. Unreachable while that gate runs
                // before any text is written; if a path ever slips through, roll the half-written
                // operator (and its @_cdecl block) back out and record an honest skip rather than
                // leaving an uncompilable P/Invoke and an orphan wrapper behind.
                RollbackOperator();
                _logger.LogWarning(ex.Message);
                ReportCollector.RecordMemberSkipped(operatorDecl, SkipReason.UnsupportedSignature,
                    "Async closure parameter cannot be bridged (non-baseline shape, or the containing member is not a @_cdecl async wrapper).");
                return false;
            }
        }

        /// <summary>
        /// Emits the C# operator overload method.
        /// </summary>
        /// <param name="csWriter">The C# code writer.</param>
        /// <param name="operatorDecl">The operator declaration.</param>
        /// <param name="signatureHandler">The signature handler.</param>
        /// <param name="typeName">The base type name (without generics).</param>
        /// <param name="typeNameWithGenerics">The type name with generic parameters (e.g., "DateResult&lt;T0&gt;").</param>
        /// <param name="pinvokeHelperContext">Optional P/Invoke helper context for generic types.</param>
        /// <param name="isReferenceType">Whether the containing type is a reference type.</param>
        /// <param name="methodEnv">The method environment for indirect result detection.</param>
        private bool EmitOperatorWrapper(CSharpWriter csWriter, OperatorDecl operatorDecl, SignatureHandler signatureHandler, string typeName, string typeNameWithGenerics, PInvokeHelperContext? pinvokeHelperContext, bool isReferenceType, MethodEnvironment methodEnv, bool usesCdeclWrapper, WrapperEmitter? callSite, OperatorMarshalling marshalling)
        {
            var symbol = operatorDecl.OperatorSymbol;
            var csOperator = GetCSharpOperator(symbol)!;
            // The operator's Swift wrapper is written @MainActor off the same decision.
            var mainActor = TypeAnnotationHelper.NeedsMainActorSurfacing(
                operatorDecl.ParentDecl, operatorDecl.UnderlyingMethod.IsMainActorIsolated, operatorDecl.UnderlyingMethod.IsNonisolated);
            var wrapperSignature = signatureHandler.GetWrapperSignature();
            var pInvokeSignature = signatureHandler.GetPInvokeSignature();

            // Bug #1: Detect if the operator return type requires indirect result allocation.
            // Non-frozen/class return types (BigUInt, BigInt) need SwiftIndirectResult.
            bool requiresIndirectResult = MarshallingHelpers.MethodRequiresIndirectResult(methodEnv);
            // The error check reads the error carrier's pointer, which needs an unsafe context.
            bool needsUnsafeBody = requiresIndirectResult || MarshallingHelpers.RequiresClassMetatypeSelf(methodEnv)
                || callSite != null || marshalling.Marshaller != null;

            // Bug #10: Build generic parameter remapping for operators on generic types.
            // Operators are static methods that may have method-own generic params shadowing the
            // type's generics (e.g., τ_1_0 for the method vs τ_0_0 for the type). Since C# operators
            // can't be generic, remap method-own params back to type-level names (T1 → T0, etc.).
            Dictionary<string, string>? genericRemap = null;
            var parentTypeDecl = operatorDecl.ParentDecl as TypeDecl;
            if (parentTypeDecl is { IsGeneric: true } && operatorDecl.UnderlyingMethod.IsGeneric)
            {
                var typeParamNames = new HashSet<string>(parentTypeDecl.GenericParameters.Select(p => p.TypeName));
                var methodOnlyParams = operatorDecl.UnderlyingMethod.GenericParameters
                    .Where(p => !typeParamNames.Contains(p.TypeName))
                    .ToList();

                if (methodOnlyParams.Count > 0 && methodOnlyParams.Count <= parentTypeDecl.GenericParameters.Count)
                {
                    genericRemap = new Dictionary<string, string>();
                    int typeParamCount = parentTypeDecl.GenericParameters.Count;
                    for (int i = 0; i < methodOnlyParams.Count; i++)
                    {
                        var methodParamCsName = NameProvider.GetCSharpGenericParameterName(
                            methodOnlyParams[i], typeParamCount + i);
                        var typeParamCsName = NameProvider.GetCSharpGenericParameterName(
                            parentTypeDecl.GenericParameters[i], i);
                        if (methodParamCsName != typeParamCsName)
                            genericRemap[methodParamCsName] = typeParamCsName;
                    }
                }
            }

            // Helper function to fix generic type names in operator signatures
            // When the type is the containing type, replace with the generic version
            // e.g., "DateResult" -> "DateResult<T0>" for generic types
            string FixGenericTypeName(string type) =>
                type == typeName ? typeNameWithGenerics : type;

            // Helper to apply method-own → type-level generic parameter remapping (Bug #10)
            string ApplyRemap(string type) => ApplyGenericRemap(type, genericRemap);

            if (operatorDecl.Kind == OperatorKind.Binary)
            {
                // Binary operator: public static ReturnType operator +(Type left, Type right)
                var parameters = wrapperSignature.Parameters.ToArray();
                if (parameters.Length < 2)
                {
                    _logger.LogWarning($"Binary operator '{symbol}' has fewer than 2 parameters.");
                    return true;
                }

                var leftParam = parameters[0];
                var rightParam = parameters[1];
                var returnType = ApplyRemap(FixGenericTypeName(wrapperSignature.ReturnType));
                var leftType = ApplyRemap(FixGenericTypeName(leftParam.Type.PublicTypeName));
                var rightType = ApplyRemap(FixGenericTypeName(rightParam.Type.PublicTypeName));

                XmlDocCommentEmitter.EmitDocComment(csWriter, operatorDecl);
                if (mainActor)
                    TypeAnnotationHelper.EmitSwiftMainActorMemberRemarks(csWriter);
                AvailabilityAttributeEmitter.EmitAvailabilityAttributes(csWriter, operatorDecl, operatorDecl.ParentDecl, emitObsolete: true);
                if (mainActor)
                    TypeAnnotationHelper.EmitSwiftMainActorMemberAttribute(csWriter);
                csWriter.WriteLine($"public static {returnType} operator {csOperator}({leftType} {leftParam.Name}, {rightType} {rightParam.Name})");
                csWriter.WriteLine("{");
                csWriter.Indent++;

                // Emit null guards for equality/inequality operators on reference types.
                // Without these, `obj == null` or `obj != null` would call .Payload on null and throw NRE.
                // An Optional operand is the exception: null is its nil, a value Swift compares, so
                // it gets no guard and reaches the call.
                if (isReferenceType && (csOperator == "==" || csOperator == "!="))
                {
                    var operandSpecs = methodEnv.MethodDecl.CSSignature.Skip(1).Select(a => a.SwiftTypeSpec).ToArray();
                    var leftIsNil = operandSpecs.Length > 0 && MarshallingHelpers.IsSwiftOptional(operandSpecs[0]);
                    var rightIsNil = operandSpecs.Length > 1 && MarshallingHelpers.IsSwiftOptional(operandSpecs[1]);
                    var leftIsNull = NullTest(leftParam.Name, leftType, typeNameWithGenerics);
                    var rightIsNull = NullTest(rightParam.Name, rightType, typeNameWithGenerics);
                    if (csOperator == "==")
                    {
                        if (!leftIsNil)
                            csWriter.WriteLine($"if ({leftIsNull}) return {rightIsNull};");
                        if (!rightIsNil)
                            csWriter.WriteLine($"if ({rightIsNull}) return false;");
                    }
                    else
                    {
                        if (!leftIsNil)
                            csWriter.WriteLine($"if ({leftIsNull}) return {NullTest(rightParam.Name, rightType, typeNameWithGenerics, negate: true)};");
                        if (!rightIsNil)
                            csWriter.WriteLine($"if ({rightIsNull}) return true;");
                    }

                    EmitDisposedOperandEqualityFallback(csWriter, operatorDecl, csOperator, leftParam.Name, leftType, rightParam.Name, rightType, typeNameWithGenerics);
                }

                // After the managed null and disposed-operand answers, which touch no Swift state, so a
                // null test stays legal off the main thread; before anything that reaches Swift.
                TypeAnnotationHelper.EmitMainActorGuard(csWriter, mainActor);

                // Non-cdecl operators consume the P/Invoke signature's collision-free marshalling
                // bases directly. Declare the same aliases ordinary wrapper bodies do before any
                // handle extraction or call argument reads them.
                if (!usesCdeclWrapper)
                    PInvokeEmitter.EmitMarshallingBaseAliases(csWriter, methodEnv);

                // The Swift @_cdecl operator wrapper is availability-gated (see EmitSwiftWrapper), so on an
                // OS below the operator's effective floor its body dereferences a weak-linked, null gated
                // symbol — an uncatchable SIGSEGV. Throw a catchable exception before reaching the P/Invoke.
                EmitOperatorAvailabilityGuard(csWriter, operatorDecl, csOperator);

                // Emit handle extraction for ObjC-bridged/rooted parameters
                EmitObjCHandleExtraction(csWriter, pInvokeSignature, methodEnv, callSite);

                if (usesCdeclWrapper)
                {
                    // @_cdecl path: marshal struct params to pointers, use SwiftIndirectResult for struct returns
                    EmitCdeclOperatorCall(csWriter, symbol, GetPInvokeMethodName(operatorDecl), returnType, parameters.Select(p => p.Name).ToArray(), pinvokeHelperContext, methodEnv, leftType);
                }
                else
                {
                    // Wrap in unsafe block when indirect result uses pointer operations or the
                    // class metatype self is built as `new SwiftSelf((void*)…)`.
                    if (needsUnsafeBody) { csWriter.WriteLine("unsafe {"); csWriter.Indent++; }

                    // Emit P/Invoke call and return
                    if (!EmitOperatorPInvokeCall(csWriter, symbol, GetPInvokeMethodName(operatorDecl), returnType, pInvokeSignature, pinvokeHelperContext, requiresIndirectResult, methodEnv, callSite, marshalling))
                        return false;

                    if (needsUnsafeBody) { csWriter.Indent--; csWriter.WriteLine("}"); }
                }

                csWriter.Indent--;
                csWriter.WriteLine("}");
            }
            else
            {
                // Unary operator: public static ReturnType operator !(Type operand)
                var parameters = wrapperSignature.Parameters.ToArray();
                if (parameters.Length < 1)
                {
                    _logger.LogWarning($"Unary operator '{symbol}' has no parameters.");
                    return true;
                }

                var operand = parameters[0];
                var returnType = ApplyRemap(FixGenericTypeName(wrapperSignature.ReturnType));
                var operandType = ApplyRemap(FixGenericTypeName(operand.Type.PublicTypeName));

                XmlDocCommentEmitter.EmitDocComment(csWriter, operatorDecl);
                if (mainActor)
                    TypeAnnotationHelper.EmitSwiftMainActorMemberRemarks(csWriter);
                AvailabilityAttributeEmitter.EmitAvailabilityAttributes(csWriter, operatorDecl, operatorDecl.ParentDecl, emitObsolete: true);
                if (mainActor)
                    TypeAnnotationHelper.EmitSwiftMainActorMemberAttribute(csWriter);
                csWriter.WriteLine($"public static {returnType} operator {csOperator}({operandType} {operand.Name})");
                csWriter.WriteLine("{");
                csWriter.Indent++;
                TypeAnnotationHelper.EmitMainActorGuard(csWriter, mainActor);

                if (!usesCdeclWrapper)
                    PInvokeEmitter.EmitMarshallingBaseAliases(csWriter, methodEnv);

                // See the binary-operator note above: guard the weak-linked gated-symbol crash before the P/Invoke.
                EmitOperatorAvailabilityGuard(csWriter, operatorDecl, csOperator);

                // Emit handle extraction for ObjC-bridged/rooted parameters
                EmitObjCHandleExtraction(csWriter, pInvokeSignature, methodEnv, callSite);

                if (usesCdeclWrapper)
                {
                    // @_cdecl path: marshal struct params to pointers
                    EmitCdeclOperatorCall(csWriter, symbol, GetPInvokeMethodName(operatorDecl), returnType, new[] { operand.Name }, pinvokeHelperContext, methodEnv, operandType);
                }
                else
                {
                    // Wrap in unsafe block when indirect result uses pointer operations or the
                    // class metatype self is built as `new SwiftSelf((void*)…)`.
                    if (needsUnsafeBody) { csWriter.WriteLine("unsafe {"); csWriter.Indent++; }

                    // Emit P/Invoke call and return
                    if (!EmitOperatorPInvokeCall(csWriter, symbol, GetPInvokeMethodName(operatorDecl), returnType, pInvokeSignature, pinvokeHelperContext, requiresIndirectResult, methodEnv, callSite, marshalling))
                        return false;

                    if (needsUnsafeBody) { csWriter.Indent--; csWriter.WriteLine("}"); }
                }

                csWriter.Indent--;
                csWriter.WriteLine("}");
            }
            return true;
        }

        /// <summary>
        /// Emits the runtime OS-version guard for a generated operator. The floor is the operator's own
        /// availability merged with its full enclosing-type chain, so an operator on an OS-gated type is
        /// guarded even when it declares no stricter floor of its own. Mirrors the guard the regular
        /// method/constructor paths get via <see cref="AvailabilityAttributeEmitter.EmitRuntimeAvailabilityGuard"/>.
        /// </summary>
        private static void EmitOperatorAvailabilityGuard(CSharpWriter csWriter, OperatorDecl operatorDecl, string csOperator)
        {
            var parentName = operatorDecl.ParentDecl?.Name;
            var description = string.IsNullOrEmpty(parentName)
                ? $"operator {csOperator}"
                : $"{parentName}.operator {csOperator}";
            AvailabilityAttributeEmitter.EmitRuntimeAvailabilityGuard(
                csWriter,
                WrapperEmitterHelpers.MergeAvailability(operatorDecl.AvailabilityAnnotations, operatorDecl.ParentDecl),
                description);
        }

        /// <summary>
        /// Emits the P/Invoke call and return statement for an operator.
        /// Handles both direct returns and indirect result allocation.
        /// <para>When <paramref name="callSite"/> is supplied, the call is bracketed by the ordinary
        /// member body's ownership and error halves: the consumed-operand leases before it, and their
        /// completion plus the error check after it — before anything reads the result.</para>
        /// </summary>
        private bool EmitOperatorPInvokeCall(CSharpWriter csWriter, string symbol, string pinvokeName, string returnType, Signature pInvokeSignature, PInvokeHelperContext? pinvokeHelperContext, bool requiresIndirectResult, MethodEnvironment? methodEnv, WrapperEmitter? callSite, OperatorMarshalling marshalling)
        {
            // An Objective-C operand crosses as the bare pointer read off its wrapper, the wrapper's
            // last use: the operand is held until the call has returned, whichever return the body
            // takes, so its finalizer cannot release the object while Swift borrows it.
            var borrowed = BorrowedObjectOperands(pInvokeSignature, methodEnv, marshalling);
            if (borrowed.Count == 0)
                return EmitOperatorPInvokeCallBody(csWriter, symbol, pinvokeName, returnType, pInvokeSignature, pinvokeHelperContext, requiresIndirectResult, methodEnv, callSite, marshalling);
            csWriter.WriteLine("try");
            csWriter.WriteLine("{");
            csWriter.Indent++;
            if (!EmitOperatorPInvokeCallBody(csWriter, symbol, pinvokeName, returnType, pInvokeSignature, pinvokeHelperContext, requiresIndirectResult, methodEnv, callSite, marshalling))
                return false;
            csWriter.Indent--;
            csWriter.WriteLine("}");
            csWriter.WriteLine("finally");
            csWriter.WriteLine("{");
            foreach (var name in borrowed)
                csWriter.WriteLine("    " + LiveHandleExpressions.ArgumentKeepAlive(name));
            csWriter.WriteLine("}");
            return true;
        }

        /// <summary>
        /// The operands whose object pointer the operator's call borrows: each Objective-C object
        /// operand, and each Optional object operand the ordinary member's projection converts.
        /// </summary>
        private static List<string> BorrowedObjectOperands(Signature pInvokeSignature, MethodEnvironment? methodEnv, OperatorMarshalling marshalling)
        {
            var names = pInvokeSignature.Parameters
                .Where(p => p.Type is MarshalledType.ObjCBridged)
                .Select(p => p.Name)
                .ToList();
            if (methodEnv != null)
                names.AddRange(marshalling.ConvertedOperands
                    .Where(operand => MarshallingHelpers.IsOptionalObjCBridged(operand.SwiftTypeSpec, methodEnv.TypeDatabase))
                    .Select(NameProvider.GetMarshallingBaseName));
            return names.Distinct(StringComparer.Ordinal).ToList();
        }

        private bool EmitOperatorPInvokeCallBody(CSharpWriter csWriter, string symbol, string pinvokeName, string returnType, Signature pInvokeSignature, PInvokeHelperContext? pinvokeHelperContext, bool requiresIndirectResult, MethodEnvironment? methodEnv, WrapperEmitter? callSite, OperatorMarshalling marshalling)
        {
            var callArgs = pInvokeSignature.CallArgumentsString(methodEnv?.SyntheticLocals, methodEnv?.SyntheticLocals);

            // The ordinary body converts its parameters before the call-site preamble; so does this one.
            if (marshalling.Marshaller is { } operandMarshaller)
            {
                foreach (var operand in marshalling.ConvertedOperands)
                {
                    if (!operandMarshaller.TryEmitCallSiteOperandConversion(csWriter, operand))
                        return false;
                }
            }

            // An inout operand stored as its raw value crosses as a reference to the caller's own
            // value, with no call-site guard of its own: its case floor runs first, as the ordinary
            // body's does. (The by-address carriers never reach here: DirectOperatorShapeTheBodyCannotCarry.)
            if (methodEnv != null)
            {
                foreach (var operand in methodEnv.MethodDecl.CSSignature.Skip(1))
                {
                    if (WrapperEmitter.DirectSimpleEnumCaseFloorStatement(operand, methodEnv) is { } caseFloor)
                        csWriter.WriteLine(caseFloor);
                }
            }

            callSite?.EmitCallSitePreamble(csWriter);

            if (requiresIndirectResult)
            {
                // Determine if the buffer should be freed after reading the return value.
                // Non-frozen structs and complex enums transfer ownership to SafeHandle via
                // NewFromPayload — the buffer must NOT be freed. All other types copy data out.
                bool transfersOwnership = false;
                if (methodEnv != null)
                {
                    var returnArg = methodEnv.MethodDecl.CSSignature.First();
                    if (returnArg.SwiftTypeSpec is NamedTypeSpec retNts && retNts.HasModule())
                    {
                        var retTypeName = SwiftTypeName.FromTypeSpec(retNts);
                        if (methodEnv.TypeDatabase.TryGetTypeRecord(retTypeName, out var retRecord))
                        {
                            bool isNonFrozenStruct = retRecord.Kind == TypeRecordKind.Struct &&
                                !MarshallingHelpers.IsTypeFrozen(retRecord);
                            bool isComplexEnum = retRecord.Kind == TypeRecordKind.Enum &&
                                !retRecord.Flags.HasFlag(TypeRecordFlags.SimpleEnum);
                            transfersOwnership = isNonFrozenStruct || isComplexEnum;
                        }
                    }
                }

                // The P/Invoke argument list already carries the registry's spelling for the
                // indirect-result local, so the declaration has to ask the same registry.
                var returnMetadataName = methodEnv?.SyntheticLocals.ReturnMetadata ?? "returnMetadata";
                var indirectResultName = methodEnv?.SyntheticLocals.SwiftIndirectResult ?? "swiftIndirectResult";

                // Declare _cdeclBuf before try so it's accessible in finally for cleanup.
                csWriter.WriteLine("void* _cdeclBuf = null;");
                csWriter.WriteLine("try");
                csWriter.WriteLine("{");
                csWriter.Indent++;
                csWriter.WriteLine($"var {returnMetadataName} = TypeMetadata.GetTypeMetadataOrThrow<{returnType}>();");
                csWriter.WriteLine($"_cdeclBuf = NativeMemory.Alloc((nuint){returnMetadataName}.Size);");
                csWriter.WriteLine($"var {indirectResultName} = new SwiftIndirectResult(_cdeclBuf);");

                // Call P/Invoke (void return — writes through SwiftIndirectResult)
                if (pinvokeHelperContext != null)
                {
                    var metadataArgs = OperatorTrailingMetadataArguments(pinvokeHelperContext, methodEnv);
                    var fullArgs = string.IsNullOrEmpty(metadataArgs) ? callArgs : string.IsNullOrEmpty(callArgs) ? metadataArgs : $"{callArgs}, {metadataArgs}";
                    csWriter.WriteLine($"{pinvokeHelperContext.HelperClassName}.{pinvokeName}({fullArgs});");
                }
                else
                {
                    csWriter.WriteLine($"{pinvokeName}({callArgs});");
                }

                // A thrown error leaves the result buffer uninitialized: check before reading it.
                callSite?.EmitCallSiteEpilogue(csWriter);
                // A non-frozen simple enum is moved out of the buffer: a case this binding does not
                // name may hold a reference, which the read alone would leak when the buffer is freed.
                if (methodEnv != null && DirectSwiftCallLowering.ClassifySimpleEnumResult(methodEnv) == DirectSimpleEnumCarrier.ByAddress)
                    csWriter.WriteLine($"return SwiftMarshal.MarshalMovedValueFromSlot<{returnType}>({indirectResultName}.Value, {returnMetadataName});");
                else
                    csWriter.WriteLine($"return SwiftMarshal.MarshalFromSwift<{returnType}>(new IntPtr({indirectResultName}.Value));");
                csWriter.Indent--;
                csWriter.WriteLine("}");
                if (transfersOwnership)
                {
                    // Ownership transfers to SafeHandle — only free on exception
                    csWriter.WriteLine("catch { NativeMemory.Free(_cdeclBuf); throw; }");
                }
                else
                {
                    // Data copied out — always free the temp buffer
                    csWriter.WriteLine("finally { NativeMemory.Free(_cdeclBuf); }");
                }
            }
            else
            {
                // Direct call path. Build the raw P/Invoke invocation expression once, then decide how its
                // result is returned. A Swift class, non-simple enum, or ObjC-bridged/bridgeable reference
                // return comes back as a raw pointer that must be re-hydrated into its projected C# type;
                // blittable, bool, and simple-enum returns are already the projected type and pass straight
                // through. Without this, a class-returning operator emits `return {pinvoke}(...)` where the
                // P/Invoke yields an IntPtr and the operator declares the projected class → CS0029.
                string call;
                if (pinvokeHelperContext != null)
                {
                    var metadataArgs = OperatorTrailingMetadataArguments(pinvokeHelperContext, methodEnv);
                    var fullArgs = string.IsNullOrEmpty(metadataArgs) ? callArgs : string.IsNullOrEmpty(callArgs) ? metadataArgs : $"{callArgs}, {metadataArgs}";
                    call = $"{pinvokeHelperContext.HelperClassName}.{pinvokeName}({fullArgs})";
                }
                else
                {
                    call = $"{pinvokeName}({callArgs})";
                }

                // An Optional object return is read by the return type's own projection, from the
                // local the ordinary body stores its result in.
                if (callSite == null && marshalling.ReturnViaProjection && marshalling.Marshaller is { } returnMarshaller)
                {
                    csWriter.WriteLine($"var {returnMarshaller.CallSiteResultLocalName} = {call};");
                    if (!returnMarshaller.TryEmitCallSiteReturnViaProjection(csWriter))
                        throw new InvalidOperationException($"Operator '{symbol}': the Optional return has no projection to read it.");
                    return true;
                }

                if (callSite == null)
                {
                    if (returnType == "void")
                        csWriter.WriteLine($"{call};");
                    else
                        EmitDirectOperatorReturn(csWriter, call, returnType, methodEnv);
                    return true;
                }

                // A thrown error leaves the result register undefined, so the raw result is held in a
                // local until the error check has run, and only then interpreted.
                if (returnType == "void")
                {
                    csWriter.WriteLine($"{call};");
                    callSite.EmitCallSiteEpilogue(csWriter);
                }
                else
                {
                    var resultLocal = callSite.CallSiteResultLocalName;
                    csWriter.WriteLine($"var {resultLocal} = {call};");
                    callSite.EmitCallSiteEpilogue(csWriter);
                    if (marshalling.ReturnViaProjection)
                    {
                        if (!callSite.TryEmitCallSiteReturnViaProjection(csWriter))
                            throw new InvalidOperationException($"Operator '{symbol}': the Optional return has no projection to read it.");
                    }
                    else
                    {
                        EmitDirectOperatorReturn(csWriter, resultLocal, returnType, methodEnv, callIsLocal: true);
                    }
                }
            }
            return true;
        }

        /// <summary>
        /// The first shape of a direct Swift-convention operator the operator body does not carry, as
        /// a phrase for the skip report, or null when it carries them all. A non-frozen enum result
        /// is carried: the body's indirect-result path reads it out of its buffer.
        /// </summary>
        private static string? DirectOperatorShapeTheBodyCannotCarry(MethodEnvironment methodEnv)
        {
            if (!DirectSwiftCallLowering.IsDirectSwiftCall(methodEnv))
                return null;
            if (methodEnv.MethodDecl.CSSignature.Skip(1).Any(a => DirectSwiftCallLowering.PassesSimpleEnumByAddress(a, methodEnv)))
                return "passes a simple enum by address";
            if (DirectSwiftCallLowering.ClassifySimpleEnumResult(methodEnv) == DirectSimpleEnumCarrier.Absent)
                return "returns a one-case frozen enum";
            if (DirectSwiftCallLowering.ReturnsOpaqueExistentialIndirectly(methodEnv))
                return "returns an opaque existential";
            return null;
        }

        /// <summary>
        /// What an operator body that calls Swift itself borrows from the ordinary member emitter:
        /// the conversion of each operand whose P/Invoke argument is a converted local, and the read
        /// of an Optional object return. <see cref="Marshaller"/> is null when it borrows nothing.
        /// </summary>
        private sealed record OperatorMarshalling(WrapperEmitter? Marshaller, IReadOnlyList<ArgumentDecl> ConvertedOperands, bool ReturnViaProjection);

        /// <summary>
        /// True when a directly-called operator returns an Optional the ordinary member reads through
        /// the return type's own projection: an Optional of an ObjC object (one nullable pointer at
        /// +1) or of a value type (an <c>Int32?</c> comes back as its payload and tag, not as the
        /// projected <c>int?</c>). Only an Optional of a Swift class, NSObject-rooted ones included,
        /// keeps the operator's own arm; an indirect result is read from its buffer.
        /// </summary>
        private static bool ReturnsOptionalReadByProjection(MethodEnvironment methodEnv)
        {
            var returnSpec = methodEnv.MethodDecl.CSSignature.First().SwiftTypeSpec;
            return !MarshallingHelpers.MethodRequiresIndirectResult(methodEnv)
                && returnSpec is NamedTypeSpec { Name: "Swift.Optional", GenericParameters.Count: 1 }
                && !MarshallingHelpers.IsOptionalSwiftClassReference(returnSpec, methodEnv.ParentDecl, methodEnv.TypeDatabase);
        }

        /// <summary>
        /// Finds the operands whose P/Invoke argument names a local the operator body does not declare
        /// itself (an operand or its marshalling base, the indirect-result carrier, or a parameter that
        /// brings its own call expression): those the ordinary parameter conversion declares. Returns
        /// the first undeclared name no operand's conversion produces, or null when every one is
        /// covered.
        /// </summary>
        private static string? FindOperandsNeedingConversion(MethodEnvironment methodEnv, SignatureHandler signatureHandler, out IReadOnlyList<ArgumentDecl> convertedOperands)
        {
            var operands = methodEnv.MethodDecl.CSSignature.Skip(1).ToList();
            var declared = new HashSet<string>(signatureHandler.GetWrapperSignature().Parameters.Select(p => p.Name));
            foreach (var operand in operands)
                declared.Add(NameProvider.GetMarshallingBaseName(operand));
            if (MarshallingHelpers.MethodRequiresIndirectResult(methodEnv))
                declared.Add(methodEnv.SyntheticLocals.SwiftIndirectResult);
            // The error slot of a throwing operator is the call site's own: its preamble declares the
            // `ref` carrier, and the `out` pointer of a wrapper or thunk is declared inline in the call.
            if (methodEnv.MethodDecl.Throws)
            {
                declared.Add("swiftError");
                declared.Add("errorPtr");
            }

            var converted = new List<ArgumentDecl>();
            foreach (var parameter in signatureHandler.GetPInvokeSignature().Parameters)
            {
                if (parameter.CallExpression is not null || declared.Contains(parameter.Name))
                    continue;
                var operand = operands.FirstOrDefault(a =>
                    NameProvider.GetBoundGenericBufferName(NameProvider.GetMarshallingBaseName(a)) == parameter.Name);
                // Only an Optional object operand (an ObjC or Swift class, or nil) is read through the
                // ordinary conversion here: its object pointer is Swift's own representation. Any
                // other converted shape (a bridged collection, a Result, an inout slot) is refused,
                // not converted.
                if (operand is null || operand.IsInOut || !IsOptionalObjectOperand(operand.SwiftTypeSpec, methodEnv))
                {
                    convertedOperands = Array.Empty<ArgumentDecl>();
                    return parameter.Name;
                }
                if (!converted.Contains(operand))
                    converted.Add(operand);
            }
            convertedOperands = converted;
            return null;
        }

        /// <summary>
        /// An Optional whose payload is a class reference, Objective-C or Swift: the one operand shape
        /// whose P/Invoke argument is the object pointer Swift itself reads, or null for nil. An
        /// Objective-C class is recognized as the ordinary member's projection recognizes it
        /// (<see cref="MarshallingHelpers.IsOptionalObjCBridged"/>, its Apple-framework fallback
        /// included), less the bridged value types and typed enums that shape also admits.
        /// </summary>
        private static bool IsOptionalObjectOperand(TypeSpec typeSpec, MethodEnvironment methodEnv)
        {
            var database = methodEnv.TypeDatabase;
            if (MarshallingHelpers.IsOptionalSwiftClassReference(typeSpec, methodEnv.ParentDecl, database))
                return true;
            if (!MarshallingHelpers.IsOptionalObjCBridged(typeSpec, database)
                || MarshallingHelpers.IsOptionalAppleTypedEnum(typeSpec, database)
                || DirectOptionalAbi.RendersAsForeignObject(typeSpec, database))
                return false;
            var payload = (NamedTypeSpec)((NamedTypeSpec)typeSpec).GenericParameters[0];
            return !database.TryGetTypeRecord(SwiftTypeName.FromModuleQualifiedName(payload.Name), out var record)
                || (record.Kind == TypeRecordKind.Class && MarshallingHelpers.IsObjCBridged(record));
        }

        /// <summary>
        /// The trailing per-parameter metadata a generic parent's operator P/Invoke takes. None for a
        /// class operator, which reads the class's generic arguments from the metatype in its self
        /// register — must agree with the <c>MetadataParameters</c> of its declaration.
        /// </summary>
        private static string OperatorTrailingMetadataArguments(PInvokeHelperContext pinvokeHelperContext, MethodEnvironment? methodEnv)
            => methodEnv is not null && MarshallingHelpers.RequiresClassMetatypeSelf(methodEnv)
                ? string.Empty
                : string.Join(", ", pinvokeHelperContext.GetMetadataArgumentList());

        /// <summary>
        /// Emits the return statement for an operator's direct-call path. A Swift class, non-simple enum,
        /// or ObjC-bridged/bridgeable reference return comes back from the P/Invoke as a raw pointer and must
        /// be marshalled into its projected C# type; all other returns (blittable, bool, simple enum) are
        /// already the projected type. Mirrors the type-record dispatch order used by the general (non-operator)
        /// return marshalling (ObjC-bridged/bridgeable → GetNSObject/GetINativeObject; Class → MarshalFromSwift;
        /// non-simple Enum → MarshalFromSwift) so operator returns don't diverge from it.
        /// <paramref name="callIsLocal"/> says <paramref name="call"/> already names a local holding the
        /// result, so an arm that reads it twice need not copy it first.
        /// </summary>
        private static void EmitDirectOperatorReturn(CSharpWriter csWriter, string call, string returnType, MethodEnvironment? methodEnv, bool callIsLocal = false)
        {
            if (methodEnv != null)
            {
                var returnArg = methodEnv.MethodDecl.CSSignature.First();

                // An Optional of one Swift class reference (Self? included) is that reference or a
                // null pointer for nil, at +1 like the class arm below. nil maps to null before
                // anything adopts the pointer; a reference is adopted as the projected class.
                if (MarshallingHelpers.IsOptionalSwiftClassReference(returnArg.SwiftTypeSpec, methodEnv.ParentDecl, methodEnv.TypeDatabase))
                {
                    var reference = call;
                    if (!callIsLocal)
                    {
                        reference = methodEnv.SyntheticLocals.Local("optionalReference");
                        csWriter.WriteLine($"var {reference} = {call};");
                    }
                    var classType = returnType.EndsWith('?') ? returnType[..^1] : returnType;
                    csWriter.WriteLine($"if ({reference} == global::System.IntPtr.Zero) return null;");
                    csWriter.WriteLine($"return ({classType})SwiftMarshal.MarshalFromSwift<{classType}>({reference});");
                    return;
                }

                // A class operator's Self is the class reference itself, returned in x0 like the
                // class arm below; it has no type record of its own to reach that arm through.
                if (MarshallingHelpers.IsClassDynamicSelf(returnArg.SwiftTypeSpec, methodEnv.ParentDecl, methodEnv.TypeDatabase))
                {
                    csWriter.WriteLine($"return ({returnType})SwiftMarshal.MarshalFromSwift<{returnType}>({call});");
                    return;
                }

                if (returnArg.SwiftTypeSpec is NamedTypeSpec retNts && retNts.HasModule())
                {
                    var retTypeName = SwiftTypeName.FromTypeSpec(retNts);
                    if (methodEnv.TypeDatabase.TryGetTypeRecord(retTypeName, out var retRecord))
                    {
                        // ObjC-bridged / bridgeable reference types: re-hydrate the raw pointer into the
                        // NSObject- or CoreFoundation-derived binding (GetNSObject / GetINativeObject).
                        if (MarshallingHelpers.IsObjCBridged(retRecord) || MarshallingHelpers.IsObjCBridgeable(retRecord))
                        {
                            if (MarshallingHelpers.IsCoreFoundationType(returnType))
                            {
                                csWriter.WriteLine($"return {MarshallingHelpers.FormatObjCBridgeCall(returnType, call, nonNull: true, ownsReference: true)};");
                            }
                            else
                            {
                                csWriter.WriteLine($"var _objcResult = {MarshallingHelpers.FormatObjCBridgeCall(returnType, call, nonNull: true)};");
                                csWriter.WriteLine("_objcResult.DangerousRelease();");
                                csWriter.WriteLine("return _objcResult;");
                            }
                            return;
                        }

                        // Swift classes return the object pointer directly (x0); non-simple enums return an
                        // opaque SafeHandle payload pointer. Both are marshalled by MarshalFromSwift.
                        bool isClass = retRecord.Kind == TypeRecordKind.Class;
                        bool isComplexEnum = retRecord.Kind == TypeRecordKind.Enum &&
                            !retRecord.Flags.HasFlag(TypeRecordFlags.SimpleEnum);
                        if (isClass || isComplexEnum)
                        {
                            csWriter.WriteLine($"return ({returnType})SwiftMarshal.MarshalFromSwift<{returnType}>({call});");
                            return;
                        }
                    }
                }
            }

            // Result is already the projected C# type — return it directly.
            csWriter.WriteLine($"return {call};");
        }

        /// <summary>
        /// Emits the @_cdecl operator call with pointer marshalling for struct params and a
        /// result-buffer pointer for struct returns. Bool returns use direct return.
        /// </summary>
        private void EmitCdeclOperatorCall(CSharpWriter csWriter, string symbol, string pinvokeName, string returnType, string[] paramNames, PInvokeHelperContext? pinvokeHelperContext, MethodEnvironment methodEnv, string? paramTypeName = null)
        {
            bool returnsBool = returnType == "bool";
            // For Bool-returning operators (comparisons), the param type is the struct type (not bool)
            var structTypeName = paramTypeName ?? returnType;

            // The operands keep their Swift-authored names on the public operator signature, so
            // every local this body declares is minted against them.
            var bodyScope = methodEnv.SyntheticLocals;

            csWriter.WriteLine("unsafe");
            csWriter.WriteLine("{");
            csWriter.Indent++;

            // Stackalloc struct params to get pointers
            foreach (var name in paramNames)
            {
                var bytesName = bodyScope.LocalComposed($"{name}Bytes");
                csWriter.WriteLine($"byte* {bytesName} = stackalloc byte[Unsafe.SizeOf<{structTypeName}>()];");
                csWriter.WriteLine($"Unsafe.Write({bytesName}, {name});");
            }

            if (returnsBool)
            {
                // Bool return: direct call with pointer args
                var ptrArgs = string.Join(", ", paramNames.Select(n => $"(IntPtr){bodyScope.LocalComposed($"{n}Bytes")}"));
                csWriter.WriteLine($"return {pinvokeName}({ptrArgs});");
            }
            else
            {
                // Struct return: the @_cdecl wrapper takes the result buffer as its first ordinary
                // argument, so it travels as an IntPtr. SwiftIndirectResult is the Swift
                // convention's indirect-result register carrier and is invalid on a C import.
                var cdeclReturnMetadataName = bodyScope.ReturnMetadata;
                var cdeclIndirectResultName = bodyScope.SwiftIndirectResult;
                csWriter.WriteLine("void* _cdeclBuf = null;");
                csWriter.WriteLine("try");
                csWriter.WriteLine("{");
                csWriter.Indent++;
                csWriter.WriteLine($"var {cdeclReturnMetadataName} = TypeMetadata.GetTypeMetadataOrThrow<{returnType}>();");
                csWriter.WriteLine($"_cdeclBuf = NativeMemory.Alloc((nuint){cdeclReturnMetadataName}.Size);");
                csWriter.WriteLine($"var {cdeclIndirectResultName} = (IntPtr)_cdeclBuf;");

                var ptrArgs = string.Join(", ", paramNames.Select(n => $"(IntPtr){bodyScope.LocalComposed($"{n}Bytes")}"));
                csWriter.WriteLine($"{pinvokeName}({cdeclIndirectResultName}, {ptrArgs});");
                csWriter.WriteLine($"return SwiftMarshal.MarshalFromSwift<{returnType}>({cdeclIndirectResultName});");

                csWriter.Indent--;
                csWriter.WriteLine("}");
                csWriter.WriteLine("finally { NativeMemory.Free(_cdeclBuf); }");
            }

            csWriter.Indent--;
            csWriter.WriteLine("}");
        }

        /// <summary>
        /// Emits handle extraction for ObjC-bridged/rooted parameters in operator wrappers.
        /// For each parameter with ObjCBridged type, emits: IntPtr {name}Handle = {name}.Handle;
        /// This is needed because CallArgumentsString() generates "{name}Handle" references.
        /// <para>The handle local lands in the same scope as the operands, so an operand spelled
        /// like another operand's handle local would redeclare it. This declaration and the call
        /// site both mint the name through the body's scope, which answers the same for the same
        /// spelling — and answers with the plain spelling whenever no operand holds it.</para>
        /// </summary>
        private static void EmitObjCHandleExtraction(CSharpWriter csWriter, Signature pInvokeSignature, MethodEnvironment methodEnv, WrapperEmitter? callSite)
        {
            foreach (var param in pInvokeSignature.Parameters)
            {
                if (param.Type is MarshalledType.ObjCBridged)
                {
                    // The P/Invoke parameter name is the authoritative marshalling base. When it
                    // differs from the public operand, EmitMarshallingBaseAliases declared it just
                    // above, so both this handle local and CallArgumentsString read the same source.
                    var handleName = Signature.ObjCHandleLocalName(param, methodEnv.SyntheticLocals);
                    // An operand the callee consumes crosses at +1, exactly as an ordinary member's
                    // ObjC argument does.
                    var operand = methodEnv.MethodDecl.CSSignature.Skip(1)
                        .FirstOrDefault(a => NameProvider.GetMarshallingBaseName(a) == param.Name);
                    bool handedOver = operand != null
                        && CalleeArgumentOwnership.IsHandedOverToCallee(methodEnv.MethodDecl, operand);
                    var liveHandle = LiveHandleExpressions.ObjCArgument(param.Name, param.Name);
                    if (!handedOver)
                        csWriter.WriteLine($"IntPtr {handleName} = {liveHandle};");
                    else if (callSite is not null)
                        // The call-site emitter holds the lease and completes it after the call.
                        callSite.EmitCallSiteObjCArgumentHandle(csWriter, handleName, liveHandle, param.Name, handedOverToCallee: true);
                    else
                        throw new InvalidOperationException($"Operator operand '{param.Name}' is consumed but the body has no call site to hand it over.");
                }
            }
        }

        /// <summary>
        /// Applies generic parameter remapping to a type string using word-boundary matching.
        /// Used for Bug #10: operator method-own generic params (T1) → type-level params (T0).
        /// </summary>
        private static string ApplyGenericRemap(string type, Dictionary<string, string>? remap)
        {
            if (remap == null || remap.Count == 0) return type;
            foreach (var kvp in remap)
            {
                type = Regex.Replace(type, $@"\b{kvp.Key}\b", kvp.Value);
            }
            return type;
        }

        /// <summary>
        /// Emits the PInvoke declaration for an operator.
        /// When using @_cdecl wrapper, emits Cdecl calling convention with pointer params
        /// and SwiftIndirectResult for struct returns.
        /// </summary>
        /// <param name="pinvokeHelperContext">Optional P/Invoke helper context for generic types.</param>
        private void EmitOperatorPInvoke(CSharpWriter csWriter, OperatorDecl operatorDecl, MethodEnvironment methodEnv, SignatureHandler signatureHandler, ITypeDatabase typeDatabase, PInvokeHelperContext? pinvokeHelperContext, bool usesCdeclWrapper = false,
            ModuleEmissionContext? emissionContext = null)
        {
            var methodDecl = operatorDecl.UnderlyingMethod;
            var moduleDecl = methodDecl.ModuleDecl ?? throw new ArgumentNullException(nameof(methodDecl.ModuleDecl));

            var pinvokeName = GetPInvokeMethodName(operatorDecl);
            // Use wrapper library path when operator has @_cdecl wrapper
            var libPath = methodDecl.UsesWrapperLibrary
                ? typeDatabase.AsyncLibraryName ?? typeDatabase.GetLibraryPath(moduleDecl.Name)
                : typeDatabase.GetLibraryPath(moduleDecl.Name);
            var pInvokeSignature = signatureHandler.GetPInvokeSignature();

            // Defense in depth for the async closure bridge, matching PInvokeEmitter.EmitPInvoke.
            // The operator path builds its own P/Invoke text rather than routing through that
            // emitter, so the shared refusal has to be restated here or the operator becomes the
            // one member kind that can ship an unsupported-type placeholder in a P/Invoke
            // signature — output that does not compile. The handler-layer gate above is supposed
            // to have skipped such an operator already; this makes a future gap fail at generation
            // time, and the caller's transaction rolls the half-written operator back out.
            if (pInvokeSignature.HasUnbridgeableAsyncClosureParameter)
            {
                throw new UnbridgeableAsyncClosureException(pinvokeName);
            }

            // The EntryPoint is a C entry point only when the operator's @_cdecl wrapper or its
            // native thunk carries the call. Otherwise it is the Swift-mangled `$s…` symbol, which
            // Swift compiles with the Swift calling convention; pairing that symbol with
            // CallConvCdecl reads return values and self/parameters from the wrong registers.
            var callingConvention = usesCdeclWrapper || methodDecl.UsesNativeThunk
                ? PInvokeCallingConvention.Cdecl
                : PInvokeCallingConvention.Swift;
            string returnType;
            string parametersString;
            IReadOnlyList<string> carriers = Array.Empty<string>();

            if (usesCdeclWrapper)
            {
                var returnArg = methodDecl.CSSignature.FirstOrDefault();
                bool returnsBool = returnArg != null && MarshallingHelpers.IsBoolType(returnArg.SwiftTypeSpec);

                // Struct returns → void (result through a leading buffer pointer), Bool returns → bool
                returnType = returnsBool ? pInvokeSignature.ReturnType : "void";

                // Build pointer parameter list
                var paramParts = new List<string>();
                if (!returnsBool)
                    paramParts.Add("IntPtr swiftIndirectResult");
                foreach (var p in pInvokeSignature.Parameters)
                    paramParts.Add($"IntPtr {p.Name}");
                parametersString = string.Join(", ", paramParts);
            }
            else
            {
                // A tuple the import returns by value is declared as the sequential struct that
                // carries it, beside the import.
                (returnType, carriers) = pInvokeSignature.WithResultTupleCarrier(pinvokeName);
                parametersString = pInvokeSignature.PInvokeParametersString();
            }

            if (pinvokeHelperContext != null)
            {
                PInvokeEmitter.EmitDirectTupleCarriers(pinvokeHelperContext, pinvokeName, carriers);
                // Collect to helper context for generic types. The same callingConvention
                // selection as the direct path applies: when the @_cdecl wrapper was NOT
                // emitted (operator on a class / non-frozen-struct parent), the EntryPoint
                // remains the Swift-mangled symbol and MUST be paired with CallConvSwift
                // (PInvokeDeclaration's default of Cdecl reproduces the same register-
                // mismatch that arises when a Swift-mangled symbol is paired with Cdecl for
                // non-generic parents).
                var declaration = new PInvokeDeclaration
                {
                    LibraryPath = libPath,
                    EntryPoint = methodEnv.EmissionSymbol,
                    MethodName = pinvokeName,
                    ReturnType = returnType,
                    ParametersString = parametersString,
                    CallingConvention = callingConvention,
                    IsAsync = false,
                    // A class operator reads the class's generic arguments from the metatype in
                    // the self register; it takes no trailing metadata.
                    MetadataParameters = MarshallingHelpers.RequiresClassMetatypeSelf(methodEnv)
                        ? Array.Empty<string>()
                        : pinvokeHelperContext.GetMetadataParameterDeclarations(),
                    EmissionContext = emissionContext ?? methodEnv.EmissionContext
                };
                pinvokeHelperContext.AddDeclaration(declaration);
            }
            else
            {
                // Emit directly for non-generic types
                PInvokeEmitter.EmitDirectTupleCarriers(csWriter, carriers);
                PInvokeEmitHelper.EmitDeclaration(csWriter, new PInvokeEmissionInfo
                {
                    LibraryPath = libPath,
                    EntryPoint = methodEnv.EmissionSymbol,
                    MethodName = pinvokeName,
                    ReturnType = returnType,
                    ParametersString = parametersString,
                    CallingConvention = callingConvention,
                    IsUnsafe = usesCdeclWrapper,
                    EmissionContext = emissionContext ?? methodEnv.EmissionContext
                });
            }
        }

        /// <summary>
        /// Emits a synthesized paired operator (e.g., != from ==).
        /// </summary>
        /// <param name="csWriter">The C# code writer.</param>
        /// <param name="existingOperator">The existing operator that has been defined.</param>
        /// <param name="missingOperator">The paired operator that needs to be synthesized.</param>
        /// <param name="typeName">The name of the containing type (with generic parameters).</param>
        /// <param name="typeDatabase">Type database used to project the source operator's operand types so the synthesized pair matches them. When null, the operands fall back to the containing type on both sides (correct for the common homogeneous operator; used by lightweight unit tests).</param>
        public void EmitSynthesizedPairedOperator(CSharpWriter csWriter, OperatorDecl existingOperator, string missingOperator, string typeName, ITypeDatabase? typeDatabase = null, bool isReferenceType = false)
        {
            var existingSymbol = existingOperator.OperatorSymbol;
            var methodDecl = existingOperator.UnderlyingMethod;

            // Get the parameter types from the existing operator
            var paramArgs = methodDecl.CSSignature.Skip(1).ToArray();

            if (paramArgs.Length < 2)
            {
                _logger.LogWarning($"Cannot synthesize paired operator '{missingOperator}' from '{existingSymbol}' - insufficient parameters.");
                return;
            }

            // The synthesized pair MUST use the SAME operand types as the source operator, or C#
            // rejects it: a heterogeneous Swift operator (e.g. `static func ==(PayloadComparator,
            // QuarantinedPayload)`) paired with a hardcoded homogeneous `!=(T, T)` yields CS0216
            // (each operator's required partner has different operand types, so neither is matched).
            // Project the operands the same way EmitOperatorWrapper does — the parent operand carries
            // the generic form (typeName), the other operand its own projected public type.
            var (leftType, rightType) = ResolveSynthesizedOperandTypes(existingOperator, typeName, typeDatabase);
            // As on the declared operator, an Optional operand's null is nil, which the declared
            // operator passes to Swift: it gets no guard here either.
            var leftIsNil = MarshallingHelpers.IsSwiftOptional(paramArgs[0].SwiftTypeSpec);
            var rightIsNil = MarshallingHelpers.IsSwiftOptional(paramArgs[1].SwiftTypeSpec);

            if (missingOperator == "!=" && existingSymbol == "==")
            {
                // Synthesize != from ==: negate the result
                csWriter.WriteLine($"public static bool operator !=({leftType} left, {rightType} right)");
                csWriter.WriteLine("{");
                csWriter.Indent++;
                if (isReferenceType)
                {
                    if (!leftIsNil)
                        csWriter.WriteLine($"if ({NullTest("left", leftType, typeName)}) return {NullTest("right", rightType, typeName, negate: true)};");
                    if (!rightIsNil)
                        csWriter.WriteLine($"if ({NullTest("right", rightType, typeName)}) return true;");
                }
                csWriter.WriteLine("return !(left == right);");
                csWriter.Indent--;
                csWriter.WriteLine("}");
            }
            else if (missingOperator == "==" && existingSymbol == "!=")
            {
                // Synthesize == from !=: negate the result
                csWriter.WriteLine($"public static bool operator ==({leftType} left, {rightType} right)");
                csWriter.WriteLine("{");
                csWriter.Indent++;
                if (isReferenceType)
                {
                    if (!leftIsNil)
                        csWriter.WriteLine($"if ({NullTest("left", leftType, typeName)}) return {NullTest("right", rightType, typeName)};");
                    if (!rightIsNil)
                        csWriter.WriteLine($"if ({NullTest("right", rightType, typeName)}) return false;");
                }
                csWriter.WriteLine("return !(left != right);");
                csWriter.Indent--;
                csWriter.WriteLine("}");
            }
            else if (missingOperator == ">" && existingSymbol == "<")
            {
                // Synthesize > from <: swap parameters
                csWriter.WriteLine($"public static bool operator >({leftType} left, {rightType} right)");
                csWriter.WriteLine("{");
                csWriter.Indent++;
                csWriter.WriteLine("return right < left;");
                csWriter.Indent--;
                csWriter.WriteLine("}");
            }
            else if (missingOperator == "<" && existingSymbol == ">")
            {
                // Synthesize < from >: swap parameters
                csWriter.WriteLine($"public static bool operator <({leftType} left, {rightType} right)");
                csWriter.WriteLine("{");
                csWriter.Indent++;
                csWriter.WriteLine("return right > left;");
                csWriter.Indent--;
                csWriter.WriteLine("}");
            }
            else if (missingOperator == ">=" && existingSymbol == "<=")
            {
                // Synthesize >= from <=: swap parameters
                csWriter.WriteLine($"public static bool operator >=({leftType} left, {rightType} right)");
                csWriter.WriteLine("{");
                csWriter.Indent++;
                csWriter.WriteLine("return right <= left;");
                csWriter.Indent--;
                csWriter.WriteLine("}");
            }
            else if (missingOperator == "<=" && existingSymbol == ">=")
            {
                // Synthesize <= from >=: swap parameters
                csWriter.WriteLine($"public static bool operator <=({leftType} left, {rightType} right)");
                csWriter.WriteLine("{");
                csWriter.Indent++;
                csWriter.WriteLine("return right >= left;");
                csWriter.Indent--;
                csWriter.WriteLine("}");
            }
            else
            {
                _logger.LogWarning($"Cannot synthesize paired operator '{missingOperator}' from '{existingSymbol}'.");
            }
        }

        /// <summary>
        /// Projects the two operand C# type names of a binary operator exactly as
        /// <see cref="EmitOperatorWrapper"/> renders them, so a synthesized partner operator's
        /// operand list matches the source (a mismatch is CS0216). The parent-type operand is
        /// rendered with generic parameters (<paramref name="typeNameWithGenerics"/>); the other
        /// operand keeps its own projected public type.
        /// </summary>
        private static (string leftType, string rightType) ResolveSynthesizedOperandTypes(
            OperatorDecl operatorDecl, string typeNameWithGenerics, ITypeDatabase? typeDatabase)
        {
            // No type database (lightweight unit tests): fall back to the containing type on both
            // sides — correct for the common homogeneous operator, and the only shape those tests use.
            if (typeDatabase == null)
                return (typeNameWithGenerics, typeNameWithGenerics);

            var methodEnv = new MethodEnvironment(operatorDecl.UnderlyingMethod, typeDatabase);
            var wrapperParams = new SignatureHandler(methodEnv).GetWrapperSignature().Parameters.ToArray();

            // The bare parent name that EmitOperatorWrapper replaces with the generic form.
            var baseParentName = typeNameWithGenerics;
            var lt = typeNameWithGenerics.IndexOf('<');
            if (lt >= 0) baseParentName = typeNameWithGenerics.Substring(0, lt);

            string Fix(string type) => type == baseParentName ? typeNameWithGenerics : type;

            var leftType = wrapperParams.Length > 0 ? Fix(wrapperParams[0].Type.PublicTypeName) : typeNameWithGenerics;
            var rightType = wrapperParams.Length > 1 ? Fix(wrapperParams[1].Type.PublicTypeName) : typeNameWithGenerics;
            return (leftType, rightType);
        }

        /// <summary>
        /// Validates operators and emits any missing paired operators.
        /// </summary>
        /// <remarks>
        /// C# pairs operators per operand list, not per symbol: <c>==(T, T)</c> and <c>==(T, int)</c>
        /// each need their own <c>!=</c> with the same operands (CS0216 otherwise). Presence is
        /// therefore keyed by symbol and both projected operand types, so every overload gets its own
        /// partner. A relational partner is synthesized by swapping the operands of the source
        /// operator, which needs the source symbol over the reversed operand list: for a homogeneous
        /// operator that is the source itself, and for a heterogeneous <c>&lt;(A, B)</c> it is a declared
        /// <c>&lt;(B, A)</c>. Without one no correct body exists, so nothing is synthesized and the
        /// source operator's missing partner (CS0216, reported on the source) withdraws it through the
        /// verify-recover loop, the same outcome as refusing it.
        /// </remarks>
        /// <param name="csWriter">The C# code writer.</param>
        /// <param name="emittedOperators">The operators this type actually emitted. A partner is synthesized
        /// from one of these only: an overload of the same symbol that was refused would give the partner
        /// operands no emitted operator takes.</param>
        /// <param name="typeName">The name of the containing type.</param>
        public void ValidateAndEmitPairs(CSharpWriter csWriter, IReadOnlyList<OperatorDecl> emittedOperators, string typeName, ISet<string> emittedSymbols, ITypeDatabase? typeDatabase = null, bool isReferenceType = false)
        {
            var operands = emittedOperators
                .Select(op => ResolveSynthesizedOperandTypes(op, typeName, typeDatabase))
                .ToArray();
            var defined = new HashSet<(string Symbol, string Left, string Right)>();
            for (int i = 0; i < emittedOperators.Count; i++)
            {
                if (emittedSymbols.Contains(emittedOperators[i].OperatorSymbol))
                    defined.Add((emittedOperators[i].OperatorSymbol, operands[i].leftType, operands[i].rightType));
            }

            for (int i = 0; i < emittedOperators.Count; i++)
            {
                var op = emittedOperators[i];
                var symbol = op.OperatorSymbol;
                var (leftType, rightType) = operands[i];
                if (!emittedSymbols.Contains(symbol)) continue;

                var pairedSymbol = GetRequiredPairedOperator(symbol);
                if (pairedSymbol == null || defined.Contains((pairedSymbol, leftType, rightType)))
                    continue;

                if (IsRelationalOperator(symbol) && leftType != rightType && !defined.Contains((symbol, rightType, leftType)))
                {
                    _logger.LogWarning($"Operator '{symbol}({leftType}, {rightType})' on '{typeName}' has no '{pairedSymbol}' over the same operands and no '{symbol}({rightType}, {leftType})' to derive one from; no partner is synthesized.");
                    continue;
                }

                _logger.LogInformation($"Synthesizing paired operator '{pairedSymbol}({leftType}, {rightType})' from '{symbol}' for type '{typeName}'.");
                EmitSynthesizedPairedOperator(csWriter, op, pairedSymbol, typeName, typeDatabase, isReferenceType);
                ReportCollector.RecordMemberSynthesized(BindingItemKind.Operator, pairedSymbol, op.ParentDecl);
                defined.Add((pairedSymbol, leftType, rightType));
                emittedSymbols.Add(pairedSymbol);
                csWriter.WriteLine();
            }

            DefinesEquality = defined.Any(d => d.Symbol is "==" or "!=");
            DefinesHomogeneousEquality = defined.Any(d =>
                d.Symbol == "==" && d.Left == d.Right && IsParentOperand(d.Left, typeName));
        }

        /// <summary>
        /// Whether the last <see cref="ValidateAndEmitPairs"/> left the type with a C# <c>==</c> or
        /// <c>!=</c>, declared or synthesized.
        /// </summary>
        public bool DefinesEquality { get; private set; }

        /// <summary>
        /// Whether the last <see cref="ValidateAndEmitPairs"/> left the type with <c>==</c> over two
        /// operands of the type itself.
        /// </summary>
        public bool DefinesHomogeneousEquality { get; private set; }

        /// <summary>
        /// A type that declares <c>operator ==</c> or <c>operator !=</c> must override
        /// <see cref="object.Equals(object)"/> and <see cref="object.GetHashCode"/> (CS0660, CS0661,
        /// errors under the warnings-as-errors build a consumer may use). A Swift <c>Equatable</c>
        /// type gets both from its equality writer; this covers a type whose <c>==</c> is a plain
        /// static function without the conformance. <c>Equals</c> calls the type's own <c>==</c>
        /// when one takes two operands of the type, and the hash is then constant, as for an
        /// <c>Equatable</c> type that is not <c>Hashable</c>: Swift gives no hash consistent with an
        /// arbitrary <c>==</c>. Without such an <c>==</c> both keep the inherited behaviour.
        /// Call after <see cref="ValidateAndEmitPairs"/>.
        /// </summary>
        /// <param name="csWriter">The writer of the type body.</param>
        /// <param name="typeName">The containing type's C# name.</param>
        /// <param name="keepInheritedEquality">Keep the base type's Equals/GetHashCode even for a
        /// homogeneous <c>==</c>: set for a class whose base already defines a value equality and
        /// a hash matching it (an NSObject subclass's isEqual:/hash), which an arbitrary
        /// <c>==</c> paired with a constant hash would contradict for base-typed callers.</param>
        public void EmitObjectEqualityOverrides(CSharpWriter csWriter, string typeName, bool keepInheritedEquality = false)
        {
            if (!DefinesEquality)
                return;

            if (DefinesHomogeneousEquality && !keepInheritedEquality)
            {
                csWriter.WriteLine("public override bool Equals(object? obj)");
                csWriter.WriteLine("{");
                csWriter.Indent++;
                csWriter.WriteLine($"return obj is {typeName} other && this == other;");
                csWriter.Indent--;
                csWriter.WriteLine("}");
                csWriter.WriteLine();
                csWriter.WriteLine("public override int GetHashCode()");
                csWriter.WriteLine("{");
                csWriter.Indent++;
                csWriter.WriteLine("return 0;");
                csWriter.Indent--;
                csWriter.WriteLine("}");
            }
            else
            {
                csWriter.WriteLine("public override bool Equals(object? obj) => base.Equals(obj);");
                csWriter.WriteLine();
                csWriter.WriteLine("public override int GetHashCode() => base.GetHashCode();");
            }
            csWriter.WriteLine();
        }

        /// <summary>
        /// Whether a projected operand type names the containing type: the operator emitter renders
        /// it either as the bare containing name or fully qualified.
        /// </summary>
        private static bool IsParentOperand(string operandType, string containingType)
        {
            const string GlobalPrefix = "global::";
            var operand = operandType.StartsWith(GlobalPrefix, StringComparison.Ordinal) ? operandType.Substring(GlobalPrefix.Length) : operandType;
            var containing = containingType.StartsWith(GlobalPrefix, StringComparison.Ordinal) ? containingType.Substring(GlobalPrefix.Length) : containingType;
            return operand == containing || operand.EndsWith("." + containing, StringComparison.Ordinal);
        }

        /// <summary>
        /// The null test of an equality operand on a reference type. The containing type's own operand
        /// (<see cref="IsParentOperand"/>) is a class and takes <c>is null</c> directly; any other operand may be a value type (a
        /// <c>nint</c> beside the parent in <c>==(T, Int)</c>), where <c>is null</c> does not compile
        /// (CS0037), so it is tested through <c>object</c>, which is never null for a value type.
        /// </summary>
        private static string NullTest(string name, string operandType, string containingType, bool negate = false)
        {
            var pattern = negate ? "is not null" : "is null";
            return IsParentOperand(operandType, containingType) ? $"{name} {pattern}" : $"(object?){name} {pattern}";
        }

        /// <summary>
        /// A class's <c>==</c> or <c>!=</c> on two of its own operands answers by reference identity
        /// when either operand is disposed, as the class's <c>Equals</c> does, instead of throwing:
        /// a disposed wrapper has no Swift object to compare, and an equality operator must not throw.
        /// The live-operand path still reads each handle through a disposal check, so an operand
        /// disposed between this test and the call is refused before Swift runs.
        /// </summary>
        private static void EmitDisposedOperandEqualityFallback(CSharpWriter csWriter, OperatorDecl operatorDecl, string csOperator,
            string leftName, string leftType, string rightName, string rightType, string containingType)
        {
            if (operatorDecl.ParentDecl is not ClassDecl
                || !IsParentOperand(leftType, containingType)
                || !IsParentOperand(rightType, containingType))
                return;
            string handle(string name) => $"((global::Swift.Runtime.ISwiftObject){name}).SwiftHandle";
            var identity = $"ReferenceEquals({leftName}, {rightName})";
            csWriter.WriteLine($"if ({handle(leftName)} == IntPtr.Zero || {handle(rightName)} == IntPtr.Zero) return {(csOperator == "==" ? identity : "!" + identity)};");
        }

        private static bool IsRelationalOperator(string symbol) =>
            symbol is "<" or ">" or "<=" or ">=";

        /// <summary>
        /// Checks if the operators list contains an explicit equality operator.
        /// </summary>
        /// <param name="operators">The list of operators.</param>
        /// <returns>True if == operator is explicitly defined.</returns>
        public static bool HasExplicitEqualityOperator(List<OperatorDecl> operators) =>
            operators.Any(o => o.OperatorSymbol == "==");

        /// <summary>
        /// Checks if the operators list contains an explicit inequality operator.
        /// </summary>
        /// <param name="operators">The list of operators.</param>
        /// <returns>True if != operator is explicitly defined.</returns>
        public static bool HasExplicitInequalityOperator(List<OperatorDecl> operators) =>
            operators.Any(o => o.OperatorSymbol == "!=");

        /// <summary>
        /// Checks if an equality operator will be emitted (either explicit or synthesized from !=).
        /// </summary>
        /// <param name="operators">The list of operators.</param>
        /// <returns>True if == operator will be present in the generated code.</returns>
        public static bool WillHaveEqualityOperator(List<OperatorDecl> operators) =>
            HasExplicitEqualityOperator(operators) || HasExplicitInequalityOperator(operators);

        /// <summary>
        /// Checks if an inequality operator will be emitted (either explicit or synthesized from ==).
        /// </summary>
        /// <param name="operators">The list of operators.</param>
        /// <returns>True if != operator will be present in the generated code.</returns>
        public static bool WillHaveInequalityOperator(List<OperatorDecl> operators) =>
            HasExplicitInequalityOperator(operators) || HasExplicitEqualityOperator(operators);

        // ==================== Operator native thunk ====================

        /// <summary>
        /// Routes an operator of a non-generic class through a native thunk, the way a class's other
        /// static methods already go. An operator is a static member, so Swift takes the class
        /// metatype in the self register. A direct Swift-convention P/Invoke can only supply it as an
        /// untyped <c>SwiftSelf</c>, and Mono's managed-to-native wrapper may keep its GC-safe-region
        /// cookie in that same register: the post-call transition then writes thread state through
        /// the class metadata. The thunk loads the metatype itself from the class's metadata
        /// accessor and restores the register before returning, so the managed side makes a plain C
        /// call with no self. A generic class has no unspecialized metatype a thunk could load, and a
        /// shape the thunk cannot lower stays on the direct route.
        /// </summary>
        /// <returns>True when the thunk was written and the operator now targets it.</returns>
        private static bool TryRouteClassOperatorThroughNativeThunk(TypeDecl parentDecl, MethodEnvironment methodEnv,
            ModuleEmissionContext emissionContext)
        {
            if (parentDecl is not ClassDecl || parentDecl.IsGeneric)
                return false;
            // A class operator has no @_cdecl wrapper, so a class reference result (Self, Self? or
            // an Optional class) may take the thunk too.
            if (!NativeThunkEmitter.ShouldEmitThunk(methodEnv, classReferenceResultAllowed: true))
                return false;
            // A frozen operand swiftcc passes indirectly must reach the thunk as an explicit address,
            // which the member body stages and the operator body does not. On the direct route the
            // runtime's Swift lowering passes it by reference itself, so it stays there.
            if (methodEnv.MethodDecl.CSSignature.Skip(1)
                    .Any(a => NativeThunkEmitter.ForwardsParameterByAddress(a, methodEnv.TypeDatabase)))
                return false;

            var methodDecl = methodEnv.MethodDecl;
            var moduleName = parentDecl.SwiftTypeName.Module;
            if (!NativeThunkEmitter.EmitThunk(methodEnv, moduleName, emissionContext.AssemblyBuilder,
                    methodDecl.MangledName, emissionContext.X64AssemblyBuilder))
                return false;

            methodDecl.WrapperStrategy = WrapperStrategy.NativeThunk;
            methodDecl.UsesWrapperLibrary = true;
            methodEnv.PromoteSymbol(NativeThunkEmitter.GetThunkSymbol(methodDecl, moduleName));
            return true;
        }

        // ==================== Operator @_cdecl Wrapper ====================

        /// <summary>
        /// Determines if an operator should use a @_cdecl wrapper.
        /// All eligible operators get @_cdecl wrappers — CallConvSwift is eliminated.
        /// </summary>
        /// <summary>
        /// Full ABI safety check: delegates to RequiresCdeclForAbiSafety which checks
        /// non-blittable types (Bool), float fields, large structs, etc.
        /// Requires a MethodEnvironment — call from EmitOperator after env is created.
        /// </summary>
        internal static bool ShouldEmitOperatorWrapper(OperatorDecl operatorDecl, ITypeDatabase typeDatabase, SwiftWriter? swiftWriter, MethodEnvironment? methodEnv = null)
        {
            if (swiftWriter == null) return false;
            if (!WrapperValidation.IsXCFrameworkMode(typeDatabase)) return false;

            // Only frozen structs projected as C# value types need operator wrappers.
            // Non-frozen structs, classes, and enums use different P/Invoke strategies.
            var parentDecl = operatorDecl.ParentDecl as StructDecl;
            if (parentDecl == null || !parentDecl.IsFrozen) return false;

            // Skip frozen structs projected as classes (they use SafeHandle, different issue)
            if (typeDatabase.TryGetTypeRecord(parentDecl.SwiftTypeName, out var record) &&
                MarshallingHelpers.IsFrozenStructProjectedAsClass(record))
                return false;

            // Generic frozen structs need metadata arguments that the @_cdecl operator
            // wrapper path doesn't emit. Fall back to RequiresCdeclForAbiSafety for those.
            if (parentDecl.GenericParameters != null && parentDecl.GenericParameters.Count > 0)
            {
                if (methodEnv != null)
                    return WrapperValidation.RequiresCdeclForAbiSafety(methodEnv);
                return true; // Conservative fallback
            }

            // Always emit @_cdecl wrappers for non-generic frozen struct operators.
            // NativeAOT's ILC segfaults when compiling CallConvSwift P/Invoke stubs
            // for static operator functions, even on simple blittable structs (Int32/UInt32).
            // Using @_cdecl wrappers universally avoids this and is safe for both runtimes.
            return true;
        }

        /// <summary>
        /// Whether the @_cdecl operator wrapper can express <paramref name="operatorDecl"/>'s signature.
        ///
        /// <para>Both halves of that wrapper are written for an operator over its own type: the
        /// Swift side loads every operand as the parent type and names a non-Bool result by its bare
        /// name, and the C# side copies each operand into a buffer the size of the parent. An operand
        /// of any other type therefore either fails the wrapper's Swift compile, which no
        /// verify-recover round can pin on the operator, or, when the parent also declares the
        /// homogeneous overload, compiles into a call of that other overload on the bytes of a value
        /// of the wrong type. A generic result such as an Optional loses its arguments and fails the
        /// same way.</para>
        /// </summary>
        internal static bool OperatorWrapperCarriesSignature(OperatorDecl operatorDecl, TypeDecl parentDecl)
        {
            var signature = operatorDecl.UnderlyingMethod.CSSignature;
            if (signature.Count == 0) return true;

            // The ABI spells a parent moved by @_originallyDefinedIn, in its own operators too, with
            // the module that first defined it; both spellings name the one parent type.
            bool IsParentType(TypeSpec? spec) => EqualityAvailability.NamesType(spec, parentDecl);

            if (signature.Skip(1).Any(operand => !IsParentType(operand.SwiftTypeSpec)))
                return false;

            var result = signature[0].SwiftTypeSpec;
            return !(result is NamedTypeSpec { ContainsGenericParameters: true } && !IsParentType(result));
        }

        /// <summary>
        /// Gets the @_cdecl symbol name for an operator wrapper.
        /// </summary>
        private static string GetOperatorCdeclSymbol(string moduleName, string typeName, string operatorSymbol, string originalMangledName)
        {
            var safeTypeName = typeName.Replace(".", "_");
            var opName = _pinvokeMethodNames.TryGetValue(operatorSymbol, out var name) ? name : "op";
            var hash = EmitterUtility.DeterministicHash8(originalMangledName);
            return $"SBW_{moduleName}_{safeTypeName}_{opName}_{hash}";
        }

        /// <summary>
        /// Emits a Swift @_cdecl wrapper for an operator P/Invoke.
        /// Uses C-compatible types: UnsafeRawPointer for struct params, UnsafeMutableRawPointer
        /// for struct returns (via resultPtr). Bool returns are direct (C-compatible).
        /// </summary>
        /// <returns>The @_cdecl symbol name, or null if emission was skipped.</returns>
        private static string? EmitOperatorSwiftWrapper(
            SwiftWriter swiftWriter,
            OperatorDecl operatorDecl,
            TypeDecl parentDecl,
            ModuleEmissionContext ctx)
        {
            var methodDecl = operatorDecl.UnderlyingMethod;
            var moduleName = parentDecl.SwiftTypeName.Module;
            var symbolName = GetOperatorCdeclSymbol(moduleName, parentDecl.Name, operatorDecl.OperatorSymbol, methodDecl.MangledName);

            // operator wrappers carry an `_{opName}_` segment
            // (e.g. `_Equal_`, `_Add_`) that namespaces them away from regular
            // `_{methodName}_` symbols. The mangled-name hash makes the symbol unique
            // per overload. Per-kind method bucket is collision-safe.
            // Attribute to the OPERATOR, not its UnderlyingMethod: every report row for this
            // declaration is built by ReportCollector from `operatorDecl` (Kind=Operator, name =
            // the operator symbol, container = operatorDecl.ParentDecl). Registering the
            // underlying method's id instead yields Kind=Method under the method's name, which
            // can never join against the reporting identity for the same declaration.
            if (!ctx.TryAddMethodWrapperSymbol(symbolName, DeclIdFactory.ForOperator(operatorDecl)))
                return symbolName; // Already emitted, but still use it

            var moduleQualifiedSwiftName = parentDecl.SwiftTypeName.ModuleQualifiedName;
            var funcHash = EmitterUtility.DeterministicHash8(symbolName);
            var symbol = operatorDecl.OperatorSymbol;
            bool isUnary = operatorDecl.Kind == OperatorKind.Unary;

            // Determine return type in Swift
            var returnArg = methodDecl.CSSignature.FirstOrDefault();
            bool returnsBool = returnArg != null && MarshallingHelpers.IsBoolType(returnArg.SwiftTypeSpec);
            // Struct returns need resultPtr (structs are not C-representable in @_cdecl)
            bool needsResultPtr = !returnsBool;

            // Resolve the actual Swift return type (may differ from parent type for some operators)
            // A result naming the parent keeps the parent's current spelling: the ABI may spell it
            // with the module @_originallyDefinedIn names, which the wrapper does not import.
            string swiftReturnType = moduleQualifiedSwiftName;
            if (returnArg?.SwiftTypeSpec is NamedTypeSpec retNts && retNts.HasModule()
                && !EqualityAvailability.NamesType(retNts, parentDecl))
                swiftReturnType = retNts.Name;

            swiftWriter.WriteLine();
            swiftWriter.WriteLines($$"""
                // Operator @_cdecl wrapper for {{moduleQualifiedSwiftName}}.{{symbol}}.
                // Routes operator through C calling convention to avoid CallConvSwift crash on NativeAOT.
                """);

            // Emit availability annotations from the operator and ancestor chain.
            // @_cdecl wrappers are top-level functions and don't inherit enclosing type availability.
            var availability = WrapperEmitterHelpers.MergeAvailability(operatorDecl.AvailabilityAnnotations, parentDecl);
            WrapperEmitterHelpers.EmitSwiftAvailability(swiftWriter, availability);
            // The wrapper calls the operator synchronously; an operator of a main-actor type (or a
            // main-actor operator) is main-actor isolated, and swiftc refuses the call otherwise.
            WrapperEmitterHelpers.EmitMainActorIfNeeded(
                swiftWriter, parentDecl, methodDecl.IsMainActorIsolated, methodDecl.IsNonisolated);

            swiftWriter.WriteLines($$"""
                @_cdecl("{{symbolName}}")
                """);

            if (isUnary)
            {
                var paramList = needsResultPtr
                    ? "_ resultPtr: Swift.UnsafeMutableRawPointer, _ operand: Swift.UnsafeRawPointer"
                    : "_ operand: Swift.UnsafeRawPointer";
                var returnClause = needsResultPtr ? "" : " -> Swift.Bool";
                swiftWriter.WriteLine($"public func _sbw_op_{funcHash}({paramList}){returnClause} {{");
                swiftWriter.Indent++;
                swiftWriter.WriteLine($"let op = operand.load(as: {moduleQualifiedSwiftName}.self)");
                if (needsResultPtr)
                {
                    swiftWriter.WriteLine($"let result = {symbol}op");
                    swiftWriter.WriteLine($"resultPtr.initializeMemory(as: {swiftReturnType}.self, repeating: result, count: 1)");
                }
                else
                {
                    swiftWriter.WriteLine($"return {symbol}op");
                }
                swiftWriter.Indent--;
            }
            else
            {
                var paramList = needsResultPtr
                    ? "_ resultPtr: Swift.UnsafeMutableRawPointer, _ lhs: Swift.UnsafeRawPointer, _ rhs: Swift.UnsafeRawPointer"
                    : "_ lhs: Swift.UnsafeRawPointer, _ rhs: Swift.UnsafeRawPointer";
                var returnClause = needsResultPtr ? "" : " -> Swift.Bool";
                swiftWriter.WriteLine($"public func _sbw_op_{funcHash}({paramList}){returnClause} {{");
                swiftWriter.Indent++;
                swiftWriter.WriteLine($"let l = lhs.load(as: {moduleQualifiedSwiftName}.self)");
                swiftWriter.WriteLine($"let r = rhs.load(as: {moduleQualifiedSwiftName}.self)");
                if (needsResultPtr)
                {
                    swiftWriter.WriteLine($"let result = l {symbol} r");
                    swiftWriter.WriteLine($"resultPtr.initializeMemory(as: {swiftReturnType}.self, repeating: result, count: 1)");
                }
                else
                {
                    swiftWriter.WriteLine($"return l {symbol} r");
                }
                swiftWriter.Indent--;
            }

            swiftWriter.WriteLine("}");
            return symbolName;
        }

    }
}
