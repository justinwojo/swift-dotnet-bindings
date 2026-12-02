// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System.Text;

namespace BindingsGeneration;

/// <summary>
/// Async-specific bridge generation for SwiftUI Views with async dependency chains.
/// Explicit support for BlinkIDUXView pattern only.
/// </summary>
public static partial class SwiftUIBridgeEmitter
{
    /// <summary>
    /// Known async View patterns. Maps view name to its async bridge configuration.
    /// v1: Only BlinkIDUXView is supported. Other async Views remain as templates.
    /// </summary>
    private static readonly Dictionary<string, AsyncViewPattern> KnownAsyncPatterns = new()
    {
        ["BlinkIDUX.BlinkIDUXView"] = new AsyncViewPattern(
            ViewName: "BlinkIDUXView",
            SessionClassName: "SBW_BlinkIDUX_BlinkIDUXView_Session",
            ExtraSwiftImports: new[] { "BlinkID" },
            SessionFields: new[]
            {
                new AsyncSessionField("sdk", "BlinkIDSdk"),
                new AsyncSessionField("eventStream", "BlinkIDEventStream"),
                new AsyncSessionField("analyzer", "BlinkIDAnalyzer"),
                new AsyncSessionField("model", "BlinkIDUXModel"),
            },
            FlattenedParams: new[]
            {
                // Each Bool default mirrors the scanning-UX settings type this chain feeds:
                // the three presentation toggles are on by default, and the camera preference
                // is off — a document scan points at the rear camera.
                new AsyncFlatParam("licenseKey", AsyncFlatParamKind.String, "Swift.String",
                    "IntPtr", null, null),
                new AsyncFlatParam("showIntroductionAlert", AsyncFlatParamKind.Bool, "Swift.Int32",
                    "int", "!= 0", "? 1 : 0", DefaultValue: true),
                new AsyncFlatParam("showHelpButton", AsyncFlatParamKind.Bool, "Swift.Int32",
                    "int", "!= 0", "? 1 : 0", DefaultValue: true),
                new AsyncFlatParam("allowHapticFeedback", AsyncFlatParamKind.Bool, "Swift.Int32",
                    "int", "!= 0", "? 1 : 0", DefaultValue: true),
                new AsyncFlatParam("preferFrontCamera", AsyncFlatParamKind.Bool, "Swift.Int32",
                    "int", "!= 0", "? 1 : 0", DefaultValue: false),
            },
            ConstructionChain: new List<AsyncConstructionStep>
            {
                new("sdkSettings", "BlinkIDSdkSettings", IsAsync: false, Throws: false,
                    new List<ConstructionArg>
                    {
                        new("licenseKey", ConstructionArgKind.FlattenedParam, "licenseKey"),
                    }),
                new("sdk", "BlinkIDSdk", IsAsync: true, Throws: true,
                    new List<ConstructionArg>
                    {
                        new("withSettings", ConstructionArgKind.ChainReference, "sdkSettings"),
                    },
                    FactoryMethod: "createBlinkIDSdk"),
                new("eventStream", "BlinkIDEventStream", IsAsync: false, Throws: false,
                    new List<ConstructionArg>()),
                new("analyzer", "BlinkIDAnalyzer", IsAsync: true, Throws: true,
                    new List<ConstructionArg>
                    {
                        new("sdk", ConstructionArgKind.ChainReference, "sdk"),
                        new("eventStream", ConstructionArgKind.ChainReference, "eventStream"),
                    }),
                new("uxSettings", "ScanningUXSettings", IsAsync: false, Throws: false,
                    new List<ConstructionArg>
                    {
                        new("showIntroductionAlert", ConstructionArgKind.FlattenedParam, "showIntroductionAlert"),
                        new("showHelpButton", ConstructionArgKind.FlattenedParam, "showHelpButton"),
                        new("preferredCameraPosition", ConstructionArgKind.Literal, "preferFrontCameraVal ? .front : .back"),
                        new("allowHapticFeedback", ConstructionArgKind.FlattenedParam, "allowHapticFeedback"),
                    }),
                new("model", "BlinkIDUXModel", IsAsync: false, Throws: false,
                    new List<ConstructionArg>
                    {
                        new("analyzer", ConstructionArgKind.ChainReference, "analyzer"),
                        new("uxSettings", ConstructionArgKind.ChainReference, "uxSettings"),
                    }),
            },
            // The analyzer's result is an enum whose completed case carries the scan result the
            // whole UX exists to produce, so the callback offers it alongside the outcome code.
            // Only the completed case carries it: the interrupted case's associated value is a
            // different type (an alert kind), and one callback config describes one payload type,
            // so interrupted crosses as a bare code. The scan result is a non-frozen struct in the
            // dependency module, hence the Struct carrier (metadata-sized, value-witness copy).
            ResultCallback: new AsyncResultCallbackConfig(
                SourceFieldName: "analyzer",
                AwaitMethodName: "result",
                ResultCases: new[]
                {
                    new AsyncResultCase("completed", 0, CarriesPayload: true),
                    new AsyncResultCase("interrupted", 1),
                    new AsyncResultCase("cancelled", 2),
                    new AsyncResultCase("ended", 3),
                },
                Payload: new AsyncResultPayload(
                    AsyncResultPayloadKind.Struct,
                    "BlinkID.BlinkIDScanningResult",
                    "global::BlinkID.BlinkIDScanningResult")),
            ViewInitArgs: new[]
            {
                new ConstructionArg("viewModel", ConstructionArgKind.ChainReference, "model"),
            }),
    };

    /// <summary>
    /// Checks if a View matches a known async pattern.
    /// Returns the pattern if found, null otherwise.
    /// </summary>
    public static AsyncViewPattern? GetAsyncPattern(string viewName, string moduleName)
    {
        return KnownAsyncPatterns.GetValueOrDefault($"{moduleName}.{viewName}");
    }

    /// <summary>
    /// Resolves a View's async pattern from the patterns supplied on <paramref name="context"/>
    /// first and the generator's own registry second, so a caller can bridge a View the registry
    /// does not know about without their descriptors becoming part of the shipped set. With no
    /// supplied patterns this is exactly <see cref="GetAsyncPattern(string, string)"/>.
    /// </summary>
    public static AsyncViewPattern? ResolveAsyncPattern(string viewName, string moduleName, BridgeContext? context)
    {
        var external = context?.ExternalAsyncPatterns?.GetValueOrDefault($"{moduleName}.{viewName}");
        return external ?? GetAsyncPattern(viewName, moduleName);
    }

    /// <summary>
    /// Detects if a View has an async dependency in its init parameters.
    /// A parameter is an async dependency if it's a non-primitive module type
    /// (not a closure, not a standard library type) that matches a known pattern.
    /// Resolves through the same order as emission, so a View described only by
    /// <paramref name="context"/>'s supplied patterns answers the same way a registry View does.
    /// </summary>
    public static bool HasAsyncDependency(ViewBridgeInfo info, BridgeContext? context = null)
    {
        return ResolveAsyncPattern(info.ViewName, info.ModuleName, context) != null;
    }

    #region Constructor Ranking

    /// <summary>
    /// Selects the best constructor from a list of candidates for async bridge generation.
    /// Filters: non-failable, non-generic constructors only.
    /// Ranks by: fewest parameters where all are bridgeable, then shallowest async depth, then ABI order.
    /// </summary>
    public static MethodDecl? SelectBestConstructor(
        List<MethodDecl> constructors,
        BridgeContext context)
    {
        var candidates = constructors
            .Where(c => c.IsConstructor && !c.IsFailable && !c.IsGeneric)
            .ToList();

        if (candidates.Count == 0)
            return null;

        // Score each candidate: (paramCount where all bridgeable, asyncDepth, abiIndex)
        // Lower is better for all dimensions.
        MethodDecl? best = null;
        int bestParamCount = int.MaxValue;
        int bestAsyncDepth = int.MaxValue;
        int bestAbiIndex = int.MaxValue;

        for (int i = 0; i < candidates.Count; i++)
        {
            var ctor = candidates[i];
            var paramCount = ctor.CSSignature.Count - 1; // exclude return type at index 0

            // Check if all params are bridgeable (leaf or resolvable module type).
            // Module type resolution must be checked FIRST because when TypeDatabase
            // is populated, MapParameterType maps same-module classes to BoundType (leaf),
            // which would hide them from async depth counting.
            bool allBridgeable = true;
            int asyncDepth = 0;
            for (int p = 1; p < ctor.CSSignature.Count; p++)
            {
                var param = ctor.CSSignature[p];

                // Check module type first
                if (param.SwiftTypeSpec is NamedTypeSpec namedSpec && context.ModuleDecl != null)
                {
                    var resolved = ResolveModuleType(namedSpec, context.ModuleDecl);
                    if (resolved != null)
                    {
                        // Check if it has async/throws init (contributes to depth)
                        var resolvedCtors = resolved.Methods.Where(m => m.IsConstructor).ToList();
                        if (resolvedCtors.Any(c2 => c2.IsAsync || c2.Throws))
                            asyncDepth++;
                        continue;
                    }
                }

                // Not a module type — check leaf mapping
                var bridgeParam = MapParameterType(param, context);
                if (bridgeParam != null)
                    continue; // leaf type — bridgeable

                allBridgeable = false;
                break;
            }

            if (!allBridgeable)
                continue;

            // Compare: fewest params > shallowest async > ABI order
            bool isBetter = paramCount < bestParamCount
                || (paramCount == bestParamCount && asyncDepth < bestAsyncDepth)
                || (paramCount == bestParamCount && asyncDepth == bestAsyncDepth && i < bestAbiIndex);

            if (isBetter)
            {
                best = ctor;
                bestParamCount = paramCount;
                bestAsyncDepth = asyncDepth;
                bestAbiIndex = i;
            }
        }

        return best;
    }

    /// <summary>
    /// Resolves a named type spec to a TypeDecl within the same module.
    /// Returns null if the type is not found (cross-module or unknown).
    /// </summary>
    private static TypeDecl? ResolveModuleType(NamedTypeSpec namedSpec, ModuleDecl moduleDecl)
    {
        // Named types come as "Module.TypeName" — match against module types
        var fullName = namedSpec.ToString();
        var expectedPrefix = moduleDecl.Name + ".";

        // Only resolve same-module types
        if (!fullName.StartsWith(expectedPrefix, StringComparison.Ordinal))
            return null;

        var simpleName = fullName.Substring(expectedPrefix.Length);
        var resolved = moduleDecl.Types.FirstOrDefault(t => t.Name == simpleName);

        // The lookup is against the RAW module tree, so a type the ingestion-quarantine closure
        // withdrew still resolves here. Treating it as resolvable makes the bridge render a
        // constructor chain — and C# parameter/field types — naming a class the binding never
        // declares. Report it as unresolved instead: an unresolvable link collapses the chain and
        // the view degrades to the template path, which is the honest outcome.
        if (resolved is not null && EmitterFaultGate.IsDenied(DeclIdFactory.ForType(resolved), out _))
            return null;

        return resolved;
    }

    #endregion

    #region Async Pattern Inference

    private const int MaxInferenceDepth = 3;

    /// <summary>
    /// Attempts to infer an async construction pattern for a View by analyzing its
    /// constructor parameters and recursively resolving module-local type dependencies.
    /// Returns null if the view doesn't have async dependencies, has cross-module deps,
    /// or exceeds depth limits.
    /// </summary>
    public static AsyncViewPattern? InferAsyncPattern(
        ViewBridgeInfo view,
        BridgeContext context)
    {
        if (context.ModuleDecl == null)
            return null;

        var ctor = SelectBestConstructor(view.Constructors, context);
        if (ctor == null)
            return null;

        var visited = new HashSet<string>(StringComparer.Ordinal);
        var chain = new List<AsyncConstructionStep>();
        var flatParams = new List<AsyncFlatParam>();

        if (!BuildConstructionChain(ctor, context, visited, chain, flatParams, depth: 0, view.ViewName))
            return null;

        // Must have at least one async step to be classified as async
        if (!chain.Any(step => step.IsAsync || step.Throws))
            return null;

        // Collect ExtraSwiftImports from cross-module leaf parameters
        var extraImports = flatParams
            .Where(p => p.SourceModule != null && p.SourceModule != view.ModuleName)
            .Select(p => p.SourceModule!)
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        return new AsyncViewPattern(
            ViewName: view.ViewName,
            SessionClassName: InferredSessionClassName(view.ModuleName, view.Identifier),
            ExtraSwiftImports: extraImports,
            SessionFields: chain.Select(s => new AsyncSessionField(s.VariableName, s.SwiftTypeName)).ToArray(),
            FlattenedParams: flatParams.ToArray(),
            ConstructionChain: chain);
    }

    /// <summary>
    /// Recursively builds a construction chain for a constructor's parameters.
    /// Returns false if any parameter can't be resolved (template fallback).
    /// </summary>
    private static bool BuildConstructionChain(
        MethodDecl ctor,
        BridgeContext context,
        HashSet<string> visited,
        List<AsyncConstructionStep> chain,
        List<AsyncFlatParam> flatParams,
        int depth,
        string ownerTypeName)
    {
        if (depth > MaxInferenceDepth)
            return false;

        // CSSignature[0] is the return type; params start at index 1
        for (int i = 1; i < ctor.CSSignature.Count; i++)
        {
            var param = ctor.CSSignature[i];

            // Try to resolve as a same-module named type FIRST.
            // This must happen before MapParameterType because when TypeDatabase is
            // populated, MapParameterType maps same-module classes to BoundType (leaf),
            // which would prevent inference from seeing them as chain dependencies.
            if (param.SwiftTypeSpec is NamedTypeSpec namedSpec && context.ModuleDecl != null)
            {
                var resolved = ResolveModuleType(namedSpec, context.ModuleDecl);
                if (resolved != null)
                {
                    // Same-module type — treat as chain dependency
                    var resolvedCtors = resolved.Methods.Where(m => m.IsConstructor && !m.IsFailable && !m.IsGeneric).ToList();
                    var bestCtor = SelectBestConstructor(resolvedCtors, context);
                    if (bestCtor == null)
                        return false;

                    // Cycle detection: path-scoped (add before recurse, remove after)
                    var ctorIndex = resolvedCtors.IndexOf(bestCtor);
                    var visitKey = $"{resolved.Name}+{ctorIndex}";
                    if (!visited.Add(visitKey))
                        return false; // cycle detected

                    // Recurse into this type's constructor
                    bool recurseOk = BuildConstructionChain(bestCtor, context, visited, chain, flatParams, depth + 1, resolved.Name);
                    visited.Remove(visitKey); // unwind — allows DAG (shared deps across branches)

                    if (!recurseOk)
                        return false;

                    // After recursion, add this type as a chain step
                    var args = new List<ConstructionArg>();
                    for (int p = 1; p < bestCtor.CSSignature.Count; p++)
                    {
                        var innerParam = bestCtor.CSSignature[p];
                        // Check if innerParam is itself a module type (chain ref) or a leaf
                        bool isModuleType = innerParam.SwiftTypeSpec is NamedTypeSpec innerNamed
                            && ResolveModuleType(innerNamed, context.ModuleDecl) != null;
                        // ParamLabel is the View's real Swift argument label — recover the original
                        // name the parser may have rewritten for C# keyword safety (event → _event),
                        // mirroring the leaf-arg path at GetViewInitOverrideArgs. It is emitted bare
                        // at the call site (Swift accepts a keyword argument label without backticks).
                        if (isModuleType)
                        {
                            args.Add(new ConstructionArg(innerParam.GetSwiftName(), ConstructionArgKind.ChainReference, ToVariableName(innerParam)));
                        }
                        else
                        {
                            args.Add(new ConstructionArg(innerParam.GetSwiftName(), ConstructionArgKind.FlattenedParam, innerParam.Name));
                        }
                    }

                    var varName = ToVariableName(param);
                    chain.Add(new AsyncConstructionStep(
                        VariableName: varName,
                        SwiftTypeName: resolved.Name,
                        IsAsync: bestCtor.IsAsync,
                        Throws: bestCtor.Throws,
                        Args: args));
                    continue;
                }
            }

            // Not a same-module type — try leaf mapping (primitives, String, Bool, closures, TypeDB types)
            var bridgeParam = MapParameterType(param, context);
            if (bridgeParam != null)
            {
                var flatParam = BridgeParamToFlatParam(bridgeParam);
                if (flatParam == null)
                    return false; // unsupported leaf kind for async flattening

                // For cross-module types (BoundType/BoundEnum from TypeDatabase),
                // record the source module for ExtraSwiftImports.
                if (flatParam.Kind is AsyncFlatParamKind.BoundType or AsyncFlatParamKind.BoundStruct or AsyncFlatParamKind.BoundEnum
                    && param.SwiftTypeSpec is NamedTypeSpec leafNamedSpec)
                {
                    var sourceModule = ExtractSwiftModule(leafNamedSpec);
                    if (sourceModule != null)
                        flatParam = flatParam with { SourceModule = sourceModule };
                }

                flatParams.Add(flatParam);
                continue;
            }

            // Neither a resolvable module type nor a supported leaf — can't infer
            return false;
        }

        return true;
    }

    /// <summary>
    /// Converts a BridgeParameter (from leaf analysis) to an AsyncFlatParam
    /// for the async Create function signature.
    /// </summary>
    private static AsyncFlatParam? BridgeParamToFlatParam(BridgeParameter bp)
    {
        return bp.Kind switch
        {
            BridgeParameterKind.String => new AsyncFlatParam(
                bp.Name, AsyncFlatParamKind.String, "Swift.String", "IntPtr", null, null),
            BridgeParameterKind.Primitive when bp.SwiftConversion == "!= 0" => new AsyncFlatParam(
                bp.Name, AsyncFlatParamKind.Bool, "Swift.Int32", "int", "!= 0", "? 1 : 0"),
            BridgeParameterKind.Primitive => new AsyncFlatParam(
                bp.Name, AsyncFlatParamKind.Primitive, bp.SwiftAbiType, bp.CSharpPInvokeType, null, null),
            BridgeParameterKind.BoundType => new AsyncFlatParam(
                bp.Name, AsyncFlatParamKind.BoundType, "Swift.UnsafeMutableRawPointer", "IntPtr",
                null, null, BridgeTypeName: bp.BridgeTypeName, CSharpTypeName: bp.CSharpTypeName,
                IsObjCBridgeable: bp.IsObjCBridgeable),
            BridgeParameterKind.BoundStruct => new AsyncFlatParam(
                bp.Name, AsyncFlatParamKind.BoundStruct, "Swift.UnsafeMutableRawPointer", "IntPtr",
                null, null, BridgeTypeName: bp.BridgeTypeName, CSharpTypeName: bp.CSharpTypeName,
                IsObjCBridgeable: bp.IsObjCBridgeable),
            BridgeParameterKind.BoundEnum => new AsyncFlatParam(
                bp.Name, AsyncFlatParamKind.BoundEnum, bp.SwiftAbiType, bp.CSharpPInvokeType,
                null, null, BridgeTypeName: bp.BridgeTypeName, CSharpTypeName: bp.CSharpTypeName,
                IsSimpleEnum: bp.IsSimpleEnum, CaseFloorGuard: bp.CaseFloorGuard,
                CrossesAsCaseTag: bp.CrossesAsCaseTag, CaseMap: bp.CaseMap),
            _ => null, // Closures, etc. not supported in async flattening yet
        };
    }

    /// <summary>
    /// Extracts the Swift module name from a NamedTypeSpec.
    /// For "OtherModule.SomeClass", returns "OtherModule".
    /// Returns null if no module prefix is present.
    /// </summary>
    private static string? ExtractSwiftModule(NamedTypeSpec? namedSpec)
    {
        if (namedSpec == null) return null;
        var fullName = namedSpec.ToString();
        var dotIndex = fullName.IndexOf('.');
        return dotIndex > 0 ? fullName[..dotIndex] : null;
    }

    /// <summary>
    /// Generates a camelCase variable name from a parameter declaration.
    /// </summary>
    private static string ToVariableName(ArgumentDecl param)
    {
        var name = param.Name;
        if (string.IsNullOrEmpty(name))
            return "arg";
        return char.ToLowerInvariant(name[0]) + name[1..];
    }

    #endregion

    #region Async Swift Generation

    internal static void EmitAsyncSwiftBridge(
        StringBuilder sb, string moduleName, ViewBridgeInfo info, AsyncViewPattern pattern,
        ModuleEmissionContext? emissionContext)
    {
        var prefix = $"SBW_{moduleName}_{info.Identifier}";
        var sessionClass = pattern.SessionClassName;
        var handlesVar = $"{prefix}_liveHandles";

        sb.AppendLine($"// --- {info.SwiftTypeReference} (Async) ---");
        sb.AppendLine();

        // Callback typedefs
        sb.AppendLine($"/// C function pointer: (handle, userData) → called on success.");
        sb.AppendLine($"public typealias {prefix}_ReadyFn = @convention(c) (Swift.UnsafeMutableRawPointer, Swift.UnsafeMutableRawPointer?) -> Swift.Void");
        sb.AppendLine($"/// C function pointer: (msgPtr, msgLen, userData) → called on error.");
        sb.AppendLine($"public typealias {prefix}_ErrorFn = @convention(c) (Swift.UnsafePointer<Swift.UInt8>, Swift.Int, Swift.UnsafeMutableRawPointer?) -> Swift.Void");
        if (pattern.ResultCallback != null)
        {
            // The payload slot is part of the ABI whether or not this pattern carries one:
            // a payload-less pattern always passes nil there, so the shape of the Swift
            // typedef and of the C# trampoline stay in lockstep across every pattern.
            sb.AppendLine($"/// C function pointer: (resultCode, payload, userData) → called when operation completes.");
            sb.AppendLine($"public typealias {prefix}_ResultFn = @convention(c) (Swift.Int32, Swift.UnsafeMutableRawPointer?, Swift.UnsafeMutableRawPointer?) -> Swift.Void");
        }
        sb.AppendLine();

        EmitDataDrivenSessionClass(sb, prefix, sessionClass, handlesVar, info, pattern);

        // Handle tracking
        sb.AppendLine($"var {handlesVar} = Swift.Set<Swift.UnsafeMutableRawPointer>()");
        sb.AppendLine();

        // Create function (async factory)
        EmitDataDrivenAsyncCreate(sb, prefix, sessionClass, handlesVar, moduleName, info, pattern, emissionContext);

        // SwiftUI async-pattern GetViewController in `_direct_helper` bucket. Per-view `prefix` + fixed `_GetViewController` suffix — at most one per bridge.
        // GetViewController function
        emissionContext?.TryAddDirectHelperWrapperSymbol($"{prefix}_GetViewController");
        sb.AppendLine($"@_cdecl(\"{prefix}_GetViewController\")");
        sb.AppendLine($"public func {prefix}_GetViewController(");
        sb.AppendLine($"    _ handle: Swift.UnsafeMutableRawPointer?");
        sb.AppendLine(") -> Swift.UnsafeMutableRawPointer? {");
        sb.AppendLine("    return SBW_onMainThread {");
        sb.AppendLine($"        guard let handle = handle,");
        sb.AppendLine($"              {handlesVar}.contains(handle) else {{ return nil }}");
        sb.AppendLine($"        let session = Swift.Unmanaged<{sessionClass}>");
        sb.AppendLine($"            .fromOpaque(handle).takeUnretainedValue()");
        sb.AppendLine($"        return Swift.Unmanaged.passUnretained(session.hostingController).toOpaque()");
        sb.AppendLine("    }");
        sb.AppendLine("}");
        sb.AppendLine();

        // Free function — thread-aware dispatch + post-release GCHandle disposal.
        // On-main callers (explicit Dispose from `using` / SwiftUI teardown) run inline.
        // Off-main callers (the .NET finalizer thread, plus any future off-main caller)
        // dispatch async so the finalizer thread returns immediately and unblocks
        // GC.WaitForPendingFinalizers; the queued release block runs when the main run
        // loop spins. The postReleaseFreeFn trampoline frees any GCHandles the C# side
        // packed into handleBuffer — invoked strictly AFTER Unmanaged.release so Swift
        // session state cannot dereference a stale handle.
        // SwiftUI async-pattern Free in `_direct_helper` bucket. Per-view `prefix` + fixed `_Free` suffix — at most one per bridge.
        emissionContext?.TryAddDirectHelperWrapperSymbol($"{prefix}_Free");
        sb.AppendLine($"@_cdecl(\"{prefix}_Free\")");
        sb.AppendLine($"public func {prefix}_Free(");
        sb.AppendLine($"    _ handle: Swift.UnsafeMutableRawPointer?,");
        sb.AppendLine($"    _ handleBuffer: Swift.UnsafeMutableRawPointer?,");
        sb.AppendLine($"    _ handleCount: Swift.Int32,");
        sb.AppendLine($"    _ postReleaseFreeFn: Swift.UnsafeMutableRawPointer?");
        sb.AppendLine($") {{");
        sb.AppendLine($"    let release: () -> Swift.Void = {{");
        sb.AppendLine($"        if let handle = handle, {handlesVar}.remove(handle) != nil {{");
        if (pattern.ResultCallback != null)
        {
            sb.AppendLine($"            let session = Swift.Unmanaged<{sessionClass}>.fromOpaque(handle).takeUnretainedValue()");
            sb.AppendLine($"            session.cancelResultMonitor()");
        }
        sb.AppendLine($"            Swift.Unmanaged<{sessionClass}>.fromOpaque(handle).release()");
        sb.AppendLine($"        }}");
        sb.AppendLine($"        if let fnPtr = postReleaseFreeFn {{");
        sb.AppendLine($"            typealias FreeFn = @convention(c) (Swift.UnsafeMutableRawPointer?, Swift.Int32) -> Swift.Void");
        sb.AppendLine($"            let fn = Swift.unsafeBitCast(fnPtr, to: FreeFn.self)");
        sb.AppendLine($"            fn(handleBuffer, handleCount)");
        sb.AppendLine($"        }}");
        sb.AppendLine($"    }}");
        sb.AppendLine($"    if Thread.isMainThread {{ release() }}");
        sb.AppendLine($"    else {{ DispatchQueue.main.async(execute: release) }}");
        sb.AppendLine($"}}");
        sb.AppendLine();
    }

    /// <summary>
    /// Emits the Session class for data-driven async views. The session receives a
    /// pre-built UIHostingController from the Create function (where both chain outputs
    /// and flattened leaf params are in scope) and stores SessionFields for ARC retention.
    /// Intermediate chain steps that are not in SessionFields are discarded once Create
    /// returns. When ResultCallback is set, emits a resultTask field and the
    /// startResultMonitor / cancelResultMonitor helpers.
    /// </summary>
    private static void EmitDataDrivenSessionClass(
        StringBuilder sb, string prefix, string sessionClass, string handlesVar,
        ViewBridgeInfo info, AsyncViewPattern pattern)
    {
        sb.AppendLine($"final class {sessionClass} {{");
        foreach (var field in pattern.SessionFields)
        {
            sb.AppendLine($"    let {field.SwiftName}: {field.SwiftType}");
        }
        sb.AppendLine($"    let hostingController: UIHostingController<{info.SwiftTypeReference}>");
        if (pattern.ResultCallback != null)
        {
            sb.AppendLine($"    private var resultTask: {SwiftConcurrencyNames.Task}<Swift.Void, Swift.Never>?");
        }
        sb.AppendLine();

        // Session init takes session field values + pre-built hosting controller.
        sb.AppendLine($"    @MainActor");
        sb.Append($"    init(");
        var initParams = pattern.SessionFields.Select(f => $"{f.SwiftName}: {f.SwiftType}").ToList();
        initParams.Add($"hostingController: UIHostingController<{info.SwiftTypeReference}>");
        sb.Append(string.Join(",\n         ", initParams));
        sb.AppendLine(") {");

        foreach (var field in pattern.SessionFields)
        {
            sb.AppendLine($"        self.{field.SwiftName} = {field.SwiftName}");
        }
        sb.AppendLine($"        self.hostingController = hostingController");
        sb.AppendLine("    }");

        if (pattern.ResultCallback != null)
        {
            sb.AppendLine();
            EmitResultMonitor(sb, prefix, sessionClass, handlesVar, pattern.ResultCallback);
        }

        sb.AppendLine("}");
        sb.AppendLine();
    }

    /// <summary>
    /// The record's description of an async session's factory: the View initializer its Swift
    /// Create calls. The call's argument labels (<see cref="BuildViewInitArgsFromChain"/>, each
    /// argument written <c>label: value</c>, which a manifest's <c>viewInitArgs</c> supply themselves)
    /// are matched against the View's initializers as Swift matches them: each parameter takes the
    /// next argument when the label agrees, or else must supply its default. The one initializer that
    /// takes the call with the fewest defaults is the one described, so a newer SDK that adds an
    /// initializer the call now prefers moves the record. When no single initializer is known to take
    /// the call, the call's own labels describe it.
    /// </summary>
    internal static string DescribeCalledViewInit(ViewBridgeInfo info, AsyncViewPattern pattern)
    {
        var labels = BuildViewInitArgsFromChain(info, pattern)
            .Select(arg => arg[..arg.IndexOf(':')].Trim())
            .ToList();

        var candidates = info.Constructors
            .Select(ctor => (ctor, defaults: DefaultsTakingCall(ctor, labels)))
            .Where(candidate => candidate.defaults >= 0)
            .ToList();
        if (candidates.Count > 0)
        {
            int fewest = candidates.Min(candidate => candidate.defaults);
            var best = candidates.Where(candidate => candidate.defaults == fewest).ToList();
            if (best.Count == 1)
                return DescribeSessionMember(info, SessionFactory, best[0].ctor);
        }
        return $"init {info.QualifiedViewName}.init({string.Concat(labels.Select(l => (l.Length > 0 ? l : "_") + ":"))}) ({SessionFactory})";
    }

    /// <summary>
    /// How many of <paramref name="ctor"/>'s parameters supply their default when it is called with
    /// arguments labelled <paramref name="labels"/>, or -1 when it cannot take that call.
    /// </summary>
    private static int DefaultsTakingCall(MethodDecl ctor, IReadOnlyList<string> labels)
    {
        int cursor = 0, defaults = 0;
        // CSSignature[0] is the result; parameters start at index 1.
        foreach (var param in ctor.CSSignature.Skip(1))
        {
            if (param.SwiftTypeSpec.IsEmptyTuple)
                continue;
            if (cursor < labels.Count
                // The call-site label is written `label: `, or empty for an unlabeled argument.
                && string.Equals(CdeclParamMapper.BuildSwiftCallArgLabel(param).TrimEnd(' ', ':'), labels[cursor], StringComparison.Ordinal))
            {
                cursor++;
                continue;
            }
            if (!param.HasDefaultArg)
                return -1;
            defaults++;
        }
        return cursor == labels.Count ? defaults : -1;
    }

    /// <summary>
    /// Builds the View init argument list. If the pattern supplies an explicit
    /// ViewInitArgs override, uses that directly (needed for dictionary patterns
    /// where constructor metadata is unreliable or the chain variable name differs
    /// from the View's parameter label). Otherwise auto-infers from the View's
    /// first constructor by matching param labels against chain variable names.
    /// Called in the Create function scope where both chain outputs and leaf params exist.
    /// </summary>
    private static List<string> BuildViewInitArgsFromChain(
        ViewBridgeInfo info, AsyncViewPattern pattern)
    {
        if (pattern.ViewInitArgs != null)
        {
            var overrideArgs = new List<string>();
            foreach (var arg in pattern.ViewInitArgs)
            {
                var value = arg.Kind switch
                {
                    ConstructionArgKind.ChainReference => NameProvider.EscapeSwiftKeyword(arg.Value),
                    ConstructionArgKind.FlattenedParam => FormatFlatParamSwiftValue(arg.Value, pattern.FlattenedParams),
                    ConstructionArgKind.FieldAccess => arg.Value,
                    ConstructionArgKind.Literal => arg.Value,
                    _ => arg.Value,
                };
                overrideArgs.Add($"{arg.ParamLabel}: {value}");
            }
            return overrideArgs;
        }

        var args = new List<string>();
        if (info.Constructors.Count == 0)
            return args;

        var chain = pattern.ConstructionChain;
        var ctor = info.Constructors[0];
        // CSSignature[0] is return type; params start at index 1
        for (int i = 1; i < ctor.CSSignature.Count; i++)
        {
            var param = ctor.CSSignature[i];
            // Find matching chain step by variable name
            var step = chain.FirstOrDefault(s => s.VariableName == ToVariableName(param));
            // Label = the View's real Swift argument label: recover the original name the parser
            // may have rewritten for C# keyword safety (event → _event). NOT backtick-escaped —
            // Swift accepts keyword argument labels bare at a call site (escaping would only warn).
            if (step != null)
            {
                args.Add($"{param.GetSwiftName()}: {step.SwiftName}");
            }
            else
            {
                // Leaf param — apply Bool/String conversion via flattened params.
                var varName = ToVariableName(param);
                varName = FormatFlatParamSwiftValue(varName, pattern.FlattenedParams);
                args.Add($"{param.GetSwiftName()}: {varName}");
            }
        }
        return args;
    }

    private static void EmitResultMonitor(
        StringBuilder sb, string prefix, string sessionClass, string handlesVar,
        AsyncResultCallbackConfig config)
    {
        sb.AppendLine($"    @MainActor");
        sb.AppendLine($"    func startResultMonitor(handle: Swift.UnsafeMutableRawPointer,");
        sb.AppendLine($"                            resultCallback: {prefix}_ResultFn?,");
        sb.AppendLine($"                            userData: Swift.UnsafeMutableRawPointer?) {{");
        sb.AppendLine($"        let monitorSourceRef = {config.SourceFieldName}");
        sb.AppendLine($"        let cb = resultCallback");
        sb.AppendLine($"        let ud = userData");
        sb.AppendLine($"        let sessionHandle = handle");
        sb.AppendLine($"        self.resultTask = {SwiftConcurrencyNames.Task} {{ @MainActor in");
        sb.AppendLine($"            let result = await monitorSourceRef.{config.AwaitMethodName}()");
        sb.AppendLine($"            guard !{SwiftConcurrencyNames.Task}.isCancelled else {{ return }}");
        sb.AppendLine($"            guard {handlesVar}.contains(sessionHandle) else {{ return }}");
        // Bail out before producing a payload when nobody is listening: the carrier below is
        // a transfer of ownership that only the managed side can balance, so building one for
        // a nil callback would strand a retain or an allocation with no owner.
        sb.AppendLine($"            guard let cb = cb else {{ return }}");
        sb.AppendLine($"            let code: Swift.Int32");
        var payload = config.Payload;
        if (payload != null)
            sb.AppendLine($"            var payloadPtr: Swift.UnsafeMutableRawPointer? = nil");
        sb.AppendLine($"            switch result {{");
        foreach (var resultCase in config.ResultCases)
        {
            if (payload != null && resultCase.CarriesPayload)
            {
                sb.AppendLine($"            case .{resultCase.SwiftCase}(let payloadValue):");
                sb.AppendLine($"                code = {resultCase.Code}");
                EmitResultPayloadCarrier(sb, payload, "                ");
            }
            else
            {
                sb.AppendLine($"            case .{resultCase.SwiftCase}: code = {resultCase.Code}");
            }
        }
        sb.AppendLine($"            @unknown default: code = -1");
        sb.AppendLine($"            }}");
        sb.AppendLine(payload != null ? $"            cb(code, payloadPtr, ud)" : $"            cb(code, nil, ud)");
        if (payload is { Kind: AsyncResultPayloadKind.Struct })
        {
            // The carrier is lent to the callback, not given: the managed side copies out of it
            // while it is alive, and Swift takes its own allocation back down afterwards. Keeping
            // both the allocation and its matching free on this side is what lets each runtime use
            // its own allocator — handing this pointer to the managed wrapper would end up freeing
            // Swift-allocated storage through .NET's allocator.
            sb.AppendLine($"            if let payloadBuf = payloadPtr {{");
            sb.AppendLine($"                payloadBuf.assumingMemoryBound(to: {payload.SwiftTypeName}.self).deinitialize(count: 1)");
            sb.AppendLine($"                payloadBuf.deallocate()");
            sb.AppendLine($"            }}");
        }
        sb.AppendLine($"        }}");
        sb.AppendLine($"    }}");
        sb.AppendLine();
        sb.AppendLine($"    func cancelResultMonitor() {{");
        sb.AppendLine($"        resultTask?.cancel()");
        sb.AppendLine($"        resultTask = nil");
        sb.AppendLine($"    }}");
    }

    /// <summary>
    /// Emits the Swift side of the result-payload hand-off. A class is given away at +1 and the
    /// managed wrapper adopts that reference; a struct is copied into raw storage that stays
    /// Swift's, is only borrowed for the duration of the call, and is torn down once it returns.
    /// </summary>
    private static void EmitResultPayloadCarrier(
        StringBuilder sb, AsyncResultPayload payload, string indent)
    {
        switch (payload.Kind)
        {
            case AsyncResultPayloadKind.Class:
                sb.AppendLine($"{indent}payloadPtr = Swift.Unmanaged.passRetained(payloadValue).toOpaque()");
                break;

            case AsyncResultPayloadKind.Struct:
                // A struct payload may be non-frozen, so its size and layout are only knowable
                // through its metadata. initializeMemory performs the ARC-aware copy a bitwise
                // store cannot (a raw store would also require BitwiseCopyable under Swift 6).
                sb.AppendLine($"{indent}let payloadBuf = Swift.UnsafeMutableRawPointer.allocate(");
                sb.AppendLine($"{indent}    byteCount: Swift.MemoryLayout<{payload.SwiftTypeName}>.size,");
                sb.AppendLine($"{indent}    alignment: Swift.MemoryLayout<{payload.SwiftTypeName}>.alignment)");
                sb.AppendLine($"{indent}payloadBuf.initializeMemory(");
                sb.AppendLine($"{indent}    as: {payload.SwiftTypeName}.self, repeating: payloadValue, count: 1)");
                sb.AppendLine($"{indent}payloadPtr = payloadBuf");
                break;
        }
    }

    /// <summary>
    /// Data-driven async Create function emission.
    /// Iterates the ConstructionChain steps to emit the Swift @_cdecl factory.
    /// </summary>
    private static void EmitDataDrivenAsyncCreate(
        StringBuilder sb, string prefix, string sessionClass, string handlesVar,
        string moduleName, ViewBridgeInfo info, AsyncViewPattern pattern,
        ModuleEmissionContext? emissionContext)
    {
        var chain = pattern.ConstructionChain;

        // The trailing synthetic params (onReady/onError/onResult/userData) can collide with a
        // user-flattened param of the same name → Swift "invalid redeclaration". Dedup the SYNTHETIC
        // names against the flattened param names; the no-collision case yields the original names
        // (zero churn for existing views).
        var asyncNames = new SyntheticNameScope(pattern.FlattenedParams.Select(p => p.Name));
        var readyName = asyncNames.Reserve("onReady");
        var errorName = asyncNames.Reserve("onError");
        var resultName = "onResult";
        if (pattern.ResultCallback != null)
            resultName = asyncNames.Reserve("onResult");
        var udName = asyncNames.Reserve("userData");

        // SwiftUI async-pattern Create in `_direct_helper` bucket. Per-view `prefix` + fixed `_Create` suffix — at most one per bridge.
        // @_cdecl signature with flattened params + callbacks
        emissionContext?.TryAddDirectHelperWrapperSymbol($"{prefix}_Create");
        sb.AppendLine($"@_cdecl(\"{prefix}_Create\")");
        sb.Append($"public func {prefix}_Create(");

        var createParams = new List<string>();
        foreach (var param in pattern.FlattenedParams)
        {
            if (param.Kind == AsyncFlatParamKind.String)
            {
                createParams.Add($"_ {param.Name}Ptr: Swift.UnsafePointer<Swift.UInt8>?");
                createParams.Add($"_ {param.Name}Len: Swift.Int");
            }
            else if (param.Kind is AsyncFlatParamKind.BoundType or AsyncFlatParamKind.BoundStruct)
            {
                createParams.Add($"_ {param.Name}Ptr: Swift.UnsafeMutableRawPointer");
            }
            else
            {
                createParams.Add($"_ {param.SwiftName}: {param.SwiftAbiType}");
            }
        }
        createParams.Add($"_ {readyName}: {prefix}_ReadyFn?");
        createParams.Add($"_ {errorName}: {prefix}_ErrorFn?");
        if (pattern.ResultCallback != null)
        {
            createParams.Add($"_ {resultName}: {prefix}_ResultFn?");
        }
        createParams.Add($"_ {udName}: Swift.UnsafeMutableRawPointer?");

        sb.AppendLine(string.Join(",\n    ", createParams));
        sb.AppendLine(") {");

        // Guard onReady
        sb.AppendLine($"    guard let {readyName} = {readyName} else {{ return }}");
        sb.AppendLine();

        // Copy string parameters eagerly (before Task)
        foreach (var param in pattern.FlattenedParams)
        {
            if (param.Kind == AsyncFlatParamKind.String)
            {
                sb.AppendLine($"    let {param.SwiftName}: Swift.String");
                sb.AppendLine($"    if let ptr = {param.Name}Ptr, {param.Name}Len > 0 {{");
                sb.AppendLine($"        {param.SwiftName} = Swift.String(");
                sb.AppendLine($"            bytes: Swift.UnsafeBufferPointer(start: ptr, count: {param.Name}Len),");
                sb.AppendLine($"            encoding: .utf8");
                sb.AppendLine($"        ) ?? \"\"");
                sb.AppendLine($"    }} else {{");
                sb.AppendLine($"        {param.SwiftName} = \"\"");
                sb.AppendLine($"    }}");
                sb.AppendLine();
            }
        }

        // BoundType null-pointer guard + conversion (before Task)
        // Validates non-null pointers eagerly and reports via error callback instead of trapping.
        var boundTypeParams = pattern.FlattenedParams.Where(p => p.Kind is AsyncFlatParamKind.BoundType or AsyncFlatParamKind.BoundStruct).ToList();
        if (boundTypeParams.Count > 0)
        {
            var ptrNames = string.Join(" || ", boundTypeParams.Select(p => $"{p.Name}Ptr == Swift.UnsafeMutableRawPointer(bitPattern: 0)"));
            sb.AppendLine($"    if {ptrNames} {{");
            sb.AppendLine($"        if let {errorName} = {errorName} {{");
            sb.AppendLine($"            let msg = \"Null pointer passed for required object parameter\"");
            sb.AppendLine($"            let utf8 = Swift.Array(msg.utf8)");
            sb.AppendLine($"            utf8.withUnsafeBufferPointer {{ buf in");
            sb.AppendLine($"                guard let base = buf.baseAddress else {{ return }}");
            sb.AppendLine($"                {errorName}(base, buf.count, {udName})");
            sb.AppendLine($"            }}");
            sb.AppendLine($"        }}");
            sb.AppendLine($"        return");
            sb.AppendLine($"    }}");
            foreach (var param in boundTypeParams)
            {
                if (param.Kind == AsyncFlatParamKind.BoundType)
                    sb.AppendLine($"    let {param.SwiftName} = Swift.Unmanaged<{param.BridgeTypeName}>.fromOpaque({param.Name}Ptr).takeUnretainedValue()");
                else if (param.IsObjCBridgeable) // BoundStruct, ObjC-bridgeable
                    // ObjC-bridgeable struct crosses the ABI as an ObjC object pointer.
                    sb.AppendLine($"    let {param.SwiftName} = Swift.Unmanaged<Swift.AnyObject>.fromOpaque({param.Name}Ptr).takeUnretainedValue() as! {param.BridgeTypeName}");
                else // BoundStruct
                    sb.AppendLine($"    let {param.SwiftName} = {param.Name}Ptr.assumingMemoryBound(to: {param.BridgeTypeName}.self).pointee");
            }
            sb.AppendLine();
        }

        // BoundEnum conversions eagerly (before Task)
        foreach (var param in pattern.FlattenedParams)
        {
            if (param.Kind == AsyncFlatParamKind.BoundEnum)
            {
                // Out-of-range raw value reports via onError and returns instead of trapping.
                sb.AppendLine($"    guard let {param.Name}Enum = {SimpleEnumCrossing.ScalarToOptionalCase(param.CrossesAsCaseTag ? param.CaseMap : null, param.BridgeTypeName!, param.SwiftName)} else {{");
                sb.AppendLine($"        if let {errorName} = {errorName} {{");
                sb.AppendLine($"            let msg = \"Invalid raw value for {param.BridgeTypeName}\"");
                sb.AppendLine($"            let utf8 = Swift.Array(msg.utf8)");
                sb.AppendLine($"            utf8.withUnsafeBufferPointer {{ buf in");
                sb.AppendLine($"                guard let base = buf.baseAddress else {{ return }}");
                sb.AppendLine($"                {errorName}(base, buf.count, {udName})");
                sb.AppendLine($"            }}");
                sb.AppendLine($"        }}");
                sb.AppendLine($"        return");
                sb.AppendLine($"    }}");
            }
        }
        if (pattern.FlattenedParams.Any(p => p.Kind == AsyncFlatParamKind.BoundEnum))
            sb.AppendLine();

        // Bool conversions eagerly (before Task)
        foreach (var param in pattern.FlattenedParams)
        {
            if (param.Kind == AsyncFlatParamKind.Bool)
            {
                sb.AppendLine($"    let {param.Name}Val: Swift.Bool = {param.SwiftName} != 0");
            }
        }
        if (pattern.FlattenedParams.Any(p => p.Kind == AsyncFlatParamKind.Bool))
            sb.AppendLine();

        // Async Task — build each chain step, then the session + view
        bool hasThrows = chain.Any(s => s.Throws);
        sb.AppendLine($"    {SwiftConcurrencyNames.Task} {{ @MainActor in");
        if (hasThrows)
            sb.AppendLine("        do {");

        var indent = hasThrows ? "            " : "        ";

        // Emit each construction step
        foreach (var step in chain)
        {
            var tryAwait = (step.Throws ? "try " : "") + (step.IsAsync ? "await " : "");

            // Build argument list
            var args = new List<string>();
            foreach (var arg in step.Args)
            {
                var value = arg.Kind switch
                {
                    ConstructionArgKind.ChainReference => NameProvider.EscapeSwiftKeyword(arg.Value),
                    ConstructionArgKind.FlattenedParam => FormatFlatParamSwiftValue(arg.Value, pattern.FlattenedParams),
                    ConstructionArgKind.FieldAccess => arg.Value,
                    ConstructionArgKind.Literal => arg.Value,
                    _ => arg.Value,
                };
                args.Add($"{arg.ParamLabel}: {value}");
            }

            var argStr = args.Count > 0 ? string.Join(", ", args) : "";
            // Constructor call vs static factory method (e.g. BlinkIDSdk.createBlinkIDSdk(...)).
            var constructorOrFactory = step.FactoryMethod != null
                ? $"{step.SwiftTypeName}.{step.FactoryMethod}"
                : step.SwiftTypeName;
            sb.AppendLine($"{indent}let {step.SwiftName} = {tryAwait}{constructorOrFactory}({argStr})");
        }

        sb.AppendLine();

        // Build the View here in Create scope where both chain outputs and
        // flattened leaf params are available (fixes mixed chain + leaf param views)
        var viewInitArgs = BuildViewInitArgsFromChain(info, pattern);
        if (viewInitArgs.Count == 0)
            sb.AppendLine($"{indent}let rootView = {info.SwiftTypeReference}()");
        else
            sb.AppendLine($"{indent}let rootView = {info.SwiftTypeReference}({string.Join(", ", viewInitArgs)})");
        sb.AppendLine($"{indent}let hc = UIHostingController(rootView: rootView)");
        sb.AppendLine();

        // Build session — pass session field values (for retention) + pre-built hosting controller.
        // Non-retained intermediate chain steps (e.g. sdkSettings, uxSettings) are dropped here.
        sb.AppendLine($"{indent}let session = {sessionClass}(");
        // Argument LABEL is the bare field name; the VALUE stays backtick-escaped. A keyword
        // escaped as a call-site label warns ("does not need to be escaped in argument list");
        // a bare label still matches the session init's escaped declared label.
        var sessionArgs = pattern.SessionFields.Select(f => $"{indent}    {f.Name}: {f.SwiftName}").ToList();
        sessionArgs.Add($"{indent}    hostingController: hc");
        sb.AppendLine(string.Join(",\n", sessionArgs));
        sb.AppendLine($"{indent})");

        sb.AppendLine($"{indent}let handle = Swift.Unmanaged.passRetained(session).toOpaque()");
        sb.AppendLine($"{indent}{handlesVar}.insert(handle)");

        if (pattern.ResultCallback != null)
        {
            sb.AppendLine($"{indent}session.startResultMonitor(");
            sb.AppendLine($"{indent}    handle: handle,");
            sb.AppendLine($"{indent}    resultCallback: {resultName},");
            sb.AppendLine($"{indent}    userData: {udName}");
            sb.AppendLine($"{indent})");
        }

        sb.AppendLine();
        sb.AppendLine($"{indent}{readyName}(handle, {udName})");

        if (hasThrows)
        {
            sb.AppendLine("        } catch {");
            sb.AppendLine($"            if let {errorName} = {errorName} {{");
            sb.AppendLine("                let msg = \"\\(error)\"");
            sb.AppendLine("                let utf8 = Swift.Array(msg.utf8)");
            sb.AppendLine("                utf8.withUnsafeBufferPointer { buf in");
            sb.AppendLine("                    guard let base = buf.baseAddress else { return }");
            sb.AppendLine($"                    {errorName}(base, buf.count, {udName})");
            sb.AppendLine("                }");
            sb.AppendLine("            }");
            sb.AppendLine("        }");
        }

        sb.AppendLine("    }");
        sb.AppendLine("}");
        sb.AppendLine();
    }

    /// <summary>
    /// Formats a flattened parameter value for use in Swift construction step arguments.
    /// Applies Bool conversion (boolVal) and passes other types as-is.
    /// </summary>
    private static string FormatFlatParamSwiftValue(string paramName, AsyncFlatParam[] flatParams)
    {
        var param = flatParams.FirstOrDefault(p => p.Name == paramName);
        if (param != null && param.Kind == AsyncFlatParamKind.Bool)
            return $"{paramName}Val";
        if (param != null && param.Kind == AsyncFlatParamKind.BoundEnum)
            return $"{paramName}Enum";
        // BoundType uses original name (conversion creates local with the same name).
        // The bare reference targets the SwiftName-declared local, so escape Swift keywords.
        return NameProvider.EscapeSwiftKeyword(paramName);
    }

    #endregion

    #region Async C# Generation

    internal static void EmitAsyncCSharpBridge(
        StringBuilder sb, string moduleName, ViewBridgeInfo info, AsyncViewPattern pattern,
        ModuleEmissionContext? emissionContext)
    {
        var prefix = $"SBW_{moduleName}_{info.Identifier}";
        var bridgeLib = $"{moduleName}Bridge";

        // NativeMethods class
        sb.AppendLine($"    internal static partial class {info.Identifier}BridgeNativeMethods");
        sb.AppendLine("    {");
        sb.AppendLine($"        private const string BridgeLib = \"{bridgeLib}\";");
        sb.AppendLine();

        // Create P/Invoke (returns void — async factory) — build params first
        var createPInvokeParams = new List<string>();
        var csParamNames = new List<string>();
        foreach (var param in pattern.FlattenedParams)
        {
            if (param.Kind == AsyncFlatParamKind.String)
            {
                createPInvokeParams.Add($"IntPtr {param.Name}Ptr");
                createPInvokeParams.Add($"nint {param.Name}Len");
                csParamNames.Add($"{param.Name}Ptr");
                csParamNames.Add($"{param.Name}Len");
            }
            else
            {
                createPInvokeParams.Add($"{param.CSharpPInvokeType} {param.CSharpName}");
                csParamNames.Add(param.Name);
            }
        }
        // Dedup the synthetic trailing param names against the user-derived
        // extern param identifiers — two params named e.g. `userData` is CS0100. The
        // extern is called positionally, so renaming the synthetic side is sufficient;
        // the no-collision case yields the original names (zero churn for existing views).
        var csTrailingNames = new SyntheticNameScope(csParamNames);
        createPInvokeParams.Add($"IntPtr {csTrailingNames.Reserve("onReady")}");
        createPInvokeParams.Add($"IntPtr {csTrailingNames.Reserve("onError")}");
        if (pattern.ResultCallback != null)
        {
            createPInvokeParams.Add($"IntPtr {csTrailingNames.Reserve("onResult")}");
        }
        createPInvokeParams.Add($"IntPtr {csTrailingNames.Reserve("userData")}");

        foreach (var line in PInvokeEmitHelper.FormatDeclarationLines(new PInvokeEmissionInfo
        {
            LibraryPath = bridgeLib,
            EntryPoint = $"{prefix}_Create",
            MethodName = "Create",
            ReturnType = "void",
            ParametersString = string.Join(", ", createPInvokeParams),
            CallingConvention = PInvokeCallingConvention.Cdecl,
            Visibility = PInvokeVisibility.Internal,
            EmissionContext = emissionContext,
            EnforceWrapperContract = true
        }))
            sb.AppendLine($"        {line}");
        sb.AppendLine();

        // GetViewController P/Invoke
        foreach (var line in PInvokeEmitHelper.FormatDeclarationLines(new PInvokeEmissionInfo
        {
            LibraryPath = bridgeLib,
            EntryPoint = $"{prefix}_GetViewController",
            MethodName = "GetViewController",
            ReturnType = "IntPtr",
            ParametersString = "IntPtr handle",
            CallingConvention = PInvokeCallingConvention.Cdecl,
            Visibility = PInvokeVisibility.Internal,
            EmissionContext = emissionContext,
            EnforceWrapperContract = true
        }))
            sb.AppendLine($"        {line}");
        sb.AppendLine();

        // Free P/Invoke — widened to carry a GCHandle buffer + post-release trampoline
        // so Swift owns disposal ordering (the trampoline runs strictly AFTER
        // Unmanaged.release inside the dispatched block, closing the use-after-free
        // window where queued main-thread work could dereference a stale handle).
        foreach (var line in PInvokeEmitHelper.FormatDeclarationLines(new PInvokeEmissionInfo
        {
            LibraryPath = bridgeLib,
            EntryPoint = $"{prefix}_Free",
            MethodName = "Free",
            ReturnType = "void",
            ParametersString = "IntPtr handle, IntPtr handleBuffer, int handleCount, IntPtr postReleaseFreeFn",
            CallingConvention = PInvokeCallingConvention.Cdecl,
            Visibility = PInvokeVisibility.Internal,
            EmissionContext = emissionContext,
            EnforceWrapperContract = true
        }))
            sb.AppendLine($"        {line}");
        sb.AppendLine("    }");
        sb.AppendLine();

        // Session class with CreateAsync factory
        RecordSessionClass(emissionContext, info, $"{info.Identifier}Session");
        RecordSessionHandleMembers(emissionContext, info);
        sb.AppendLine($"    public sealed class {info.Identifier}Session : IDisposable");
        sb.AppendLine("    {");
        sb.AppendLine("        private IntPtr _handle;");
        sb.AppendLine("        private bool _disposed;");
        sb.AppendLine("        private GCHandle _stateHandle;");
        sb.AppendLine();
        sb.AppendLine($"        internal {info.Identifier}Session(IntPtr handle) => _handle = handle;");
        sb.AppendLine();
        sb.AppendLine("        public IntPtr Handle => !_disposed");
        sb.AppendLine($"            ? _handle");
        sb.AppendLine($"            : throw new ObjectDisposedException(nameof({info.Identifier}Session));");
        sb.AppendLine();
        sb.AppendLine("        public IntPtr GetViewController() =>");
        sb.AppendLine($"            {info.Identifier}BridgeNativeMethods.GetViewController(Handle);");
        sb.AppendLine();
        EmitTypedViewControllerAccessor(sb);

        // CreateState inner class
        sb.AppendLine($"        private sealed class CreateState");
        sb.AppendLine("        {");
        sb.AppendLine($"            public TaskCompletionSource<{info.Identifier}Session> Tcs {{ get; }}");
        var resultPayload = pattern.ResultCallback?.Payload;
        if (pattern.ResultCallback != null && resultPayload != null)
        {
            sb.AppendLine("            public Action<int>? OnResult { get; }");
            sb.AppendLine("            /// <summary>Typed result channel. Invoking it hands the payload's disposal over with it;");
            sb.AppendLine("            /// the trampoline disposes the payload itself only when this is null.</summary>");
            sb.AppendLine($"            public Action<int, {resultPayload.CSharpTypeName}?>? OnResultPayload {{ get; }}");
            sb.AppendLine($"            public CreateState(TaskCompletionSource<{info.Identifier}Session> tcs, Action<int>? onResult,");
            sb.AppendLine($"                Action<int, {resultPayload.CSharpTypeName}?>? onResultPayload)");
            sb.AppendLine("            { Tcs = tcs; OnResult = onResult; OnResultPayload = onResultPayload; }");
        }
        else if (pattern.ResultCallback != null)
        {
            sb.AppendLine("            public Action<int>? OnResult { get; }");
            sb.AppendLine($"            public CreateState(TaskCompletionSource<{info.Identifier}Session> tcs, Action<int>? onResult)");
            sb.AppendLine("            { Tcs = tcs; OnResult = onResult; }");
        }
        else
        {
            sb.AppendLine($"            public CreateState(TaskCompletionSource<{info.Identifier}Session> tcs)");
            sb.AppendLine("            { Tcs = tcs; }");
        }
        sb.AppendLine("        }");
        sb.AppendLine();

        // OnReady trampoline
        sb.AppendLine($"        [global::System.Runtime.InteropServices.UnmanagedCallersOnly(CallConvs = new[] {{ typeof(global::System.Runtime.CompilerServices.CallConvCdecl) }})]");
        sb.AppendLine("        private static void OnReadyTrampoline(IntPtr handle, IntPtr userData)");
        sb.AppendLine("        {");
        OpenUcoFailFastGuard(sb);
        sb.AppendLine("            var stateHandle = GCHandle.FromIntPtr(userData);");
        sb.AppendLine("            var state = (CreateState)stateHandle.Target!;");
        sb.AppendLine($"            var session = new {info.Identifier}Session(handle);");
        sb.AppendLine("            session._stateHandle = stateHandle;");
        sb.AppendLine("            state.Tcs.TrySetResult(session);");
        CloseUcoFailFastGuard(sb);
        sb.AppendLine("        }");
        sb.AppendLine();

        // OnError trampoline (idempotent — safe if called twice)
        sb.AppendLine($"        [global::System.Runtime.InteropServices.UnmanagedCallersOnly(CallConvs = new[] {{ typeof(global::System.Runtime.CompilerServices.CallConvCdecl) }})]");
        sb.AppendLine("        private static void OnErrorTrampoline(IntPtr msgPtr, nint msgLen, IntPtr userData)");
        sb.AppendLine("        {");
        OpenUcoFailFastGuard(sb);
        sb.AppendLine("            if (userData == IntPtr.Zero) return;");
        sb.AppendLine("            var stateHandle = GCHandle.FromIntPtr(userData);");
        sb.AppendLine("            if (!stateHandle.IsAllocated) return;");
        sb.AppendLine("            var state = (CreateState)stateHandle.Target!;");
        sb.AppendLine("            stateHandle.Free();");
        sb.AppendLine("            string msg = \"(unknown error)\";");
        sb.AppendLine("            if (msgPtr != IntPtr.Zero && msgLen > 0)");
        sb.AppendLine("            {");
        sb.AppendLine("                var bytes = new byte[(int)msgLen];");
        sb.AppendLine("                Marshal.Copy(msgPtr, bytes, 0, (int)msgLen);");
        sb.AppendLine("                msg = global::System.Text.Encoding.UTF8.GetString(bytes);");
        sb.AppendLine("            }");
        sb.AppendLine("            state.Tcs.TrySetException(new InvalidOperationException(msg));");
        CloseUcoFailFastGuard(sb);
        sb.AppendLine("        }");
        sb.AppendLine();

        // OnResult trampoline (if applicable)
        if (pattern.ResultCallback != null)
        {
            sb.AppendLine($"        [global::System.Runtime.InteropServices.UnmanagedCallersOnly(CallConvs = new[] {{ typeof(global::System.Runtime.CompilerServices.CallConvCdecl) }})]");
            sb.AppendLine($"        private static {(resultPayload is { Kind: AsyncResultPayloadKind.Struct } ? "unsafe " : "")}void OnResultTrampoline(int resultCode, IntPtr payload, IntPtr userData)");
            sb.AppendLine("        {");
            OpenUcoFailFastGuard(sb);
            if (resultPayload != null)
            {
                // Take ownership BEFORE any early return: bailing out first would strand the
                // reference Swift handed over with nothing left to balance it.
                sb.AppendLine($"            {resultPayload.CSharpTypeName}? resultPayload = null;");
                sb.AppendLine("            if (payload != IntPtr.Zero)");
                if (resultPayload.Kind == AsyncResultPayloadKind.Class)
                {
                    sb.AppendLine($"                resultPayload = global::Swift.Runtime.InteropServices.SwiftMarshal.MarshalFromSwiftObject<{resultPayload.CSharpTypeName}>(payload);");
                }
                else
                {
                    // The struct arrives in storage Swift allocated and still owns, so the managed
                    // wrapper must end up holding an INDEPENDENT copy that outlives the call. How
                    // the temporary is cleaned up afterwards depends on the projected wrapper's
                    // declared construction semantics — a wrapper that adopts the buffer keeps it,
                    // one that copies out of it leaves it orphaned — so route through the runtime's
                    // semantics-dispatching extraction rather than assuming one of those shapes.
                    sb.AppendLine("            {");
                    sb.AppendLine($"                var payloadMetadata = global::Swift.Runtime.SwiftObjectHelper<{resultPayload.CSharpTypeName}>.GetTypeMetadata();");
                    sb.AppendLine($"                resultPayload = global::Swift.Runtime.InteropServices.SwiftMarshal.MarshalExtractedPayloadValue<{resultPayload.CSharpTypeName}>(");
                    sb.AppendLine("                    (void*)payload, payloadMetadata.Size);");
                    sb.AppendLine("            }");
                }
            }
            sb.AppendLine("            if (userData != IntPtr.Zero)");
            sb.AppendLine("            {");
            sb.AppendLine("                var stateHandle = GCHandle.FromIntPtr(userData);");
            sb.AppendLine("                if (stateHandle.IsAllocated && stateHandle.Target is CreateState state)");
            sb.AppendLine("                {");
            sb.AppendLine("                    state.OnResult?.Invoke(resultCode);");
            if (resultPayload != null)
            {
                // Handing the payload to a consumer hands over disposal with it.
                sb.AppendLine("                    if (state.OnResultPayload != null)");
                sb.AppendLine("                    {");
                sb.AppendLine("                        state.OnResultPayload(resultCode, resultPayload);");
                sb.AppendLine("                        resultPayload = null;");
                sb.AppendLine("                    }");
            }
            sb.AppendLine("                }");
            sb.AppendLine("            }");
            if (resultPayload != null)
            {
                // Undelivered payload: release now rather than waiting on the finalizer, so a
                // consumer that only wants the scalar code does not accumulate native memory.
                sb.AppendLine("            (resultPayload as IDisposable)?.Dispose();");
            }
            CloseUcoFailFastGuard(sb);
            sb.AppendLine("        }");
            sb.AppendLine();
        }

        EmitDataDrivenCreateAsyncFactory(sb, info, pattern, emissionContext);

        // Dispose pattern with finalizer: GC-driven cleanup is the only fallback when a
        // SwiftUI consumer constructs a session and stores it on a struct View without
        // a using/explicit-Dispose handshake. Without the finalizer, both the +1-retained
        // native session pointer and the pinned state GCHandle leak permanently.
        RecordSessionDispose(emissionContext, info);
        sb.AppendLine("        public void Dispose()");
        sb.AppendLine("        {");
        sb.AppendLine("            Dispose(disposing: true);");
        sb.AppendLine("            GC.SuppressFinalize(this);");
        sb.AppendLine("        }");
        sb.AppendLine();
        sb.AppendLine($"        ~{info.Identifier}Session() => Dispose(disposing: false);");
        sb.AppendLine();
        sb.AppendLine("        private unsafe void Dispose(bool disposing)");
        sb.AppendLine("        {");
        sb.AppendLine("            if (_disposed) return;");
        sb.AppendLine("            _disposed = true;");
        sb.AppendLine();
        sb.AppendLine("            // Transfer GCHandle disposal to Swift: pack the state handle (if any) into");
        sb.AppendLine("            // a native buffer and let the Swift _Free wrapper invoke our post-release");
        sb.AppendLine("            // trampoline strictly AFTER Unmanaged.release runs. This closes the");
        sb.AppendLine("            // use-after-free window where queued main-thread work (e.g. a result-monitor");
        sb.AppendLine("            // task) could dereference a freed GCHandle.");
        sb.AppendLine("            IntPtr handleBuffer = IntPtr.Zero;");
        sb.AppendLine("            int handleCount = 0;");
        sb.AppendLine("            IntPtr postReleaseFreeFn = IntPtr.Zero;");
        sb.AppendLine("            if (_stateHandle.IsAllocated)");
        sb.AppendLine("            {");
        sb.AppendLine("                handleBuffer = (IntPtr)NativeMemory.Alloc((nuint)sizeof(IntPtr));");
        sb.AppendLine("                ((IntPtr*)handleBuffer)[0] = GCHandle.ToIntPtr(_stateHandle);");
        sb.AppendLine("                handleCount = 1;");
        sb.AppendLine("                _stateHandle = default;");
        sb.AppendLine("                delegate* unmanaged[Cdecl]<IntPtr, int, void> fn = &SwiftUIBridgePostReleaseHelpers.FreeGCHandles;");
        sb.AppendLine("                postReleaseFreeFn = (IntPtr)fn;");
        sb.AppendLine("            }");
        sb.AppendLine();
        sb.AppendLine($"            {info.Identifier}BridgeNativeMethods.Free(_handle, handleBuffer, handleCount, postReleaseFreeFn);");
        sb.AppendLine("            _handle = IntPtr.Zero;");
        sb.AppendLine("        }");
        sb.AppendLine("    }");
        sb.AppendLine();
    }

    /// <summary>
    /// Data-driven C# CreateAsync factory emission.
    /// Parameters and P/Invoke call are derived from the construction chain model.
    /// </summary>
    private static void EmitDataDrivenCreateAsyncFactory(
        StringBuilder sb, ViewBridgeInfo info, AsyncViewPattern pattern,
        ModuleEmissionContext? emissionContext = null)
    {
        // Factory parameter list (idiomatic C# types)
        // C# requires optional parameters after all required parameters.
        var requiredParams = new List<string>();
        var optionalParams = new List<string>();
        foreach (var param in pattern.FlattenedParams)
        {
            var type = param.Kind switch
            {
                AsyncFlatParamKind.String => "string",
                AsyncFlatParamKind.Bool => "bool",
                AsyncFlatParamKind.BoundEnum => param.CSharpTypeName ?? param.CSharpPInvokeType,
                _ => param.CSharpPInvokeType,
            };
            // A default is only emitted when the pattern data supplies one. The generator has no
            // way to read a Swift initializer's own default from the ABI, so inventing one (this
            // used to hand every Bool `= true`) states a library default we never observed — and
            // gets it wrong whenever the library disagrees.
            var defaultVal = param.Kind == AsyncFlatParamKind.Bool && param.DefaultValue is { } boolDefault
                ? (boolDefault ? " = true" : " = false")
                : "";
            if (defaultVal.Length > 0)
                optionalParams.Add($"{type} {param.CSharpName}{defaultVal}");
            else
                requiredParams.Add($"{type} {param.CSharpName}");
        }
        var resultPayload = pattern.ResultCallback?.Payload;
        if (pattern.ResultCallback != null)
        {
            optionalParams.Add("Action<int>? onResult = null");
            // Additive: the scalar channel above is untouched, and a pattern whose result
            // carries a value simply offers a second, typed channel next to it.
            if (resultPayload != null)
                optionalParams.Add($"Action<int, {resultPayload.CSharpTypeName}?>? onResultPayload = null");
        }
        requiredParams.AddRange(optionalParams);

        // CreateAsync hardcodes bookkeeping locals (tcs/state/stateHandle and the
        // readyPtr/errorPtr/resultPtr function pointers). A flattened init param projecting
        // to one of those names would shadow the local → CS0136. Escape the SYNTHETIC name through
        // a scope seeded with the factory's user-facing param identifiers. No collision → zero churn.
        var asyncFactoryUserNames = new List<string>(pattern.FlattenedParams.Select(p => p.Name));
        if (pattern.ResultCallback != null)
        {
            asyncFactoryUserNames.Add("onResult");
            if (resultPayload != null)
                asyncFactoryUserNames.Add("onResultPayload");
        }
        var asyncFactoryScope = new SyntheticNameScope(asyncFactoryUserNames);
        var tcsLocal = asyncFactoryScope.Reserve("tcs");
        var stateLocal = asyncFactoryScope.Reserve("state");
        var stateHandleLocal = asyncFactoryScope.Reserve("stateHandle");
        var readyPtrLocal = asyncFactoryScope.Reserve("readyPtr");
        var errorPtrLocal = asyncFactoryScope.Reserve("errorPtr");
        var resultPtrLocal = asyncFactoryScope.Reserve("resultPtr");

        EmitCreateAsyncDoc(sb, info, pattern, resultPayload);
        RecordSessionMember(emissionContext, $"{info.Identifier}Session", "CreateAsync", requiredParams,
            DescribeCalledViewInit(info, pattern), entrySymbol: SessionEntrySymbol(info, "Create"));
        sb.AppendLine($"        public static async Task<{info.Identifier}Session> CreateAsync({string.Join(", ", requiredParams)})");
        sb.AppendLine("        {");

        // Validate BoundType parameters are non-zero before entering native call
        var boundTypeFactoryParams = pattern.FlattenedParams.Where(p => p.Kind is AsyncFlatParamKind.BoundType or AsyncFlatParamKind.BoundStruct).ToList();
        foreach (var param in boundTypeFactoryParams)
        {
            sb.AppendLine($"            if ({param.CSharpName} == IntPtr.Zero)");
            sb.AppendLine($"                throw new ArgumentNullException(nameof({param.CSharpName}));");
        }
        if (boundTypeFactoryParams.Count > 0)
            sb.AppendLine();

        sb.AppendLine($"            var {tcsLocal} = new TaskCompletionSource<{info.Identifier}Session>(");
        sb.AppendLine("                TaskCreationOptions.RunContinuationsAsynchronously);");
        if (pattern.ResultCallback != null && resultPayload != null)
        {
            sb.AppendLine($"            var {stateLocal} = new CreateState({tcsLocal}, onResult, onResultPayload);");
        }
        else if (pattern.ResultCallback != null)
        {
            sb.AppendLine($"            var {stateLocal} = new CreateState({tcsLocal}, onResult);");
        }
        else
        {
            sb.AppendLine($"            var {stateLocal} = new CreateState({tcsLocal});");
        }
        sb.AppendLine($"            var {stateHandleLocal} = GCHandle.Alloc({stateLocal});");
        sb.AppendLine();
        sb.AppendLine("            try");
        sb.AppendLine("            {");
        sb.AppendLine("                unsafe");
        sb.AppendLine("                {");
        sb.AppendLine($"                    delegate* unmanaged[Cdecl]<IntPtr, IntPtr, void> {readyPtrLocal} = &OnReadyTrampoline;");
        sb.AppendLine($"                    delegate* unmanaged[Cdecl]<IntPtr, nint, IntPtr, void> {errorPtrLocal} = &OnErrorTrampoline;");
        if (pattern.ResultCallback != null)
        {
            sb.AppendLine($"                    delegate* unmanaged[Cdecl]<int, IntPtr, IntPtr, void> {resultPtrLocal} = &OnResultTrampoline;");
        }
        sb.AppendLine();

        // String encoding
        var stringParams = pattern.FlattenedParams.Where(p => p.Kind == AsyncFlatParamKind.String).ToList();
        foreach (var param in stringParams)
        {
            sb.AppendLine($"                    var {param.Name}Bytes = global::System.Text.Encoding.UTF8.GetBytes({param.CSharpName} ?? \"\");");
        }

        // Fixed block for strings (if any)
        if (stringParams.Count > 0)
        {
            var fixedDecls = string.Join(", ", stringParams.Select(p => $"byte* {p.Name}Ptr = {p.Name}Bytes"));
            sb.AppendLine($"                    fixed ({fixedDecls})");
            sb.AppendLine("                    {");
            EmitDataDrivenCreateAsyncCall(sb, info, pattern, "                        ", readyPtrLocal, errorPtrLocal, resultPtrLocal, stateHandleLocal);
            sb.AppendLine("                    }");
        }
        else
        {
            EmitDataDrivenCreateAsyncCall(sb, info, pattern, "                    ", readyPtrLocal, errorPtrLocal, resultPtrLocal, stateHandleLocal);
        }

        sb.AppendLine("                }");
        sb.AppendLine("            }");
        sb.AppendLine("            catch");
        sb.AppendLine("            {");
        sb.AppendLine($"                if ({stateHandleLocal}.IsAllocated) {stateHandleLocal}.Free();");
        sb.AppendLine("                throw;");
        sb.AppendLine("            }");
        sb.AppendLine();
        sb.AppendLine($"            return await {tcsLocal}.Task;");
        sb.AppendLine("        }");
        sb.AppendLine();
    }

    /// <summary>
    /// Emits the <c>CreateAsync</c> doc comment. Its reason for existing is the payload channel:
    /// the value handed to the typed callback is a managed wrapper over Swift-owned memory whose
    /// release the callback is responsible for, and that contract is only discoverable from the
    /// generated surface if it is written onto it. Every parameter is documented rather than only
    /// the payload one, so the generated binding does not compile with CS1573 on its siblings.
    /// </summary>
    private static void EmitCreateAsyncDoc(
        StringBuilder sb, ViewBridgeInfo info, AsyncViewPattern pattern, AsyncResultPayload? resultPayload)
    {
        sb.AppendLine("        /// <summary>");
        sb.AppendLine($"        /// Builds the Swift <c>{info.ViewName}</c> through its asynchronous construction chain and");
        sb.AppendLine("        /// returns a session that owns the resulting view. Dispose the session to release it.");
        sb.AppendLine("        /// </summary>");
        foreach (var param in pattern.FlattenedParams)
        {
            // A keyword-named parameter is declared `@keyword`, but its NAME is the bare word —
            // that is what a <param> tag has to match, or the tag resolves to nothing (CS1572).
            var docName = NameProvider.StripVerbatimPrefix(param.CSharpName);
            sb.AppendLine($"        /// <param name=\"{docName}\">Passed through to the Swift construction chain.</param>");
        }
        if (pattern.ResultCallback == null)
            return;

        sb.AppendLine("        /// <param name=\"onResult\">");
        sb.AppendLine("        /// Invoked with the outcome code once the view's asynchronous result resolves.");
        sb.AppendLine("        /// </param>");
        if (resultPayload == null)
            return;

        sb.AppendLine("        /// <param name=\"onResultPayload\">");
        sb.AppendLine("        /// Invoked with the outcome code and the value the result case carried, or <c>null</c> for");
        sb.AppendLine("        /// an outcome that carries none.");
        sb.AppendLine("        /// <para>");
        sb.AppendLine("        /// The callback takes ownership of that value: it is a managed wrapper over memory the");
        sb.AppendLine("        /// Swift side handed across, so dispose it once you have read what you need from it — a");
        sb.AppendLine("        /// <c>using</c> around the callback body is the usual shape. Nothing else releases it");
        sb.AppendLine("        /// while this callback is registered.");
        sb.AppendLine("        /// </para>");
        sb.AppendLine("        /// <para>");
        sb.AppendLine("        /// When this callback is not supplied the bridge disposes the value itself, so a consumer");
        sb.AppendLine("        /// using only <paramref name=\"onResult\"/> has nothing to release.");
        sb.AppendLine("        /// </para>");
        sb.AppendLine("        /// </param>");
    }

    private static void EmitDataDrivenCreateAsyncCall(
        StringBuilder sb, ViewBridgeInfo info, AsyncViewPattern pattern, string indent,
        string readyPtrLocal, string errorPtrLocal, string resultPtrLocal, string stateHandleLocal)
    {
        var nativeArgs = new List<string>();
        foreach (var param in pattern.FlattenedParams)
        {
            if (param.Kind == AsyncFlatParamKind.String)
            {
                nativeArgs.Add($"(IntPtr){param.Name}Ptr");
                nativeArgs.Add($"{param.Name}Bytes.Length");
            }
            else if (param.Kind == AsyncFlatParamKind.Bool)
            {
                nativeArgs.Add($"{param.CSharpName} ? 1 : 0");
            }
            else if (param.Kind == AsyncFlatParamKind.BoundEnum)
            {
                // Simple enums are C# enum value types — cast to the underlying int.
                // Complex enums are C# classes exposing a .RawValue property; casting the
                // class to int is CS0030 and breaks the generated binding's compile.
                nativeArgs.Add(param.IsSimpleEnum
                    ? SimpleEnumCaseFloors.ToNative(param.CaseFloorGuard, param.CSharpPInvokeType, param.CSharpName)
                    : $"{param.CSharpName}.RawValue");
            }
            else
            {
                nativeArgs.Add(param.CSharpName);
            }
        }
        nativeArgs.Add($"(IntPtr){readyPtrLocal}");
        nativeArgs.Add($"(IntPtr){errorPtrLocal}");
        if (pattern.ResultCallback != null)
        {
            nativeArgs.Add($"(IntPtr){resultPtrLocal}");
        }
        nativeArgs.Add($"GCHandle.ToIntPtr({stateHandleLocal})");

        sb.AppendLine($"{indent}{info.Identifier}BridgeNativeMethods.Create(");
        for (int i = 0; i < nativeArgs.Count; i++)
        {
            var comma = i < nativeArgs.Count - 1 ? "," : ");";
            sb.AppendLine($"{indent}    {nativeArgs[i]}{comma}");
        }
    }

    #endregion
}

/// <summary>
/// Configuration for a data-driven async View bridge pattern. The construction chain
/// describes the sequence of Swift objects created inside the async Create function;
/// <see cref="SessionFields"/> picks which of those are retained on the session class.
/// </summary>
public record AsyncViewPattern(
    string ViewName,
    string SessionClassName,
    string[] ExtraSwiftImports,
    AsyncSessionField[] SessionFields,
    AsyncFlatParam[] FlattenedParams,
    List<AsyncConstructionStep> ConstructionChain,
    AsyncResultCallbackConfig? ResultCallback = null,
    IReadOnlyList<ConstructionArg>? ViewInitArgs = null);

/// <summary>
/// Describes the result-callback machinery for async Views. When non-null on an
/// <see cref="AsyncViewPattern"/>, the generator emits the ResultFn typedef,
/// resultTask field, startResultMonitor / cancelResultMonitor helpers, plus the
/// matching C# OnResultTrampoline, CreateState(Action&lt;int&gt;?), and resultPtr wiring.
/// </summary>
/// <param name="Payload">
/// The value a result case carries, or null when the result is a bare code. When set, the
/// generator additionally emits payload extraction on the Swift side and a typed
/// <c>Action&lt;int, T?&gt;</c> callback on the C# side — <i>alongside</i> the scalar
/// <c>Action&lt;int&gt;</c>, which keeps working unchanged.
/// </param>
public record AsyncResultCallbackConfig(
    string SourceFieldName,
    string AwaitMethodName,
    IReadOnlyList<AsyncResultCase> ResultCases,
    AsyncResultPayload? Payload = null);

/// <summary>
/// One case of the result enum a monitored source resolves to: the Swift case name, the
/// integer code handed to the scalar result callback, and whether that case carries the
/// pattern's payload as an associated value.
/// </summary>
/// <param name="CarriesPayload">
/// True when the case binds the <see cref="AsyncResultCallbackConfig.Payload"/> value
/// (<c>case .completed(let value)</c>). At most one case is expected to carry it; cases
/// without a payload deliver a null pointer, so the managed callback sees a null result.
/// </param>
public record AsyncResultCase(string SwiftCase, int Code, bool CarriesPayload = false);

/// <summary>
/// The type a result case carries across the callback ABI, and how it is carried.
/// The kind decides the ownership protocol on both sides — see
/// <see cref="AsyncResultPayloadKind"/>.
/// </summary>
/// <param name="SwiftTypeName">Swift type of the associated value, as written in the Swift bridge.</param>
/// <param name="CSharpTypeName">
/// Projected C# wrapper type, emitted verbatim into the generated bridge. Qualify it when the
/// wrapper lives outside the bridge's own namespace.
/// </param>
public record AsyncResultPayload(
    AsyncResultPayloadKind Kind,
    string SwiftTypeName,
    string CSharpTypeName);

/// <summary>
/// How a result payload crosses the callback ABI. The two kinds use opposite carrier protocols —
/// a class is <i>given</i>, a struct is <i>lent</i> — but both leave the managed side holding a
/// reference it owns outright, and both balance every retain and allocation exactly once.
/// </summary>
public enum AsyncResultPayloadKind
{
    /// <summary>
    /// A Swift class. Swift passes <c>Unmanaged.passRetained(...).toOpaque()</c> (+1) and the
    /// managed wrapper adopts that reference.
    /// </summary>
    Class,

    /// <summary>
    /// A struct — including a non-frozen one, whose fields may not be read directly. Swift copies
    /// the value into value-witness-sized raw storage via <c>initializeMemory(as:repeating:count:)</c>
    /// (which performs the proper ARC-aware copy a bitwise store cannot) and <b>lends</b> that
    /// buffer for the duration of the call, tearing it down once the callback returns. The managed
    /// side therefore reads out an independent copy while the loan is live; the temporary it
    /// allocates for that copy is reclaimed according to the projected wrapper's declared
    /// construction semantics, which differ by wrapper shape (adopt the buffer vs. copy out of it).
    /// </summary>
    Struct,
}

/// <summary>
/// A single step in an async construction chain.
/// Each step represents creating one intermediate object that the View depends on.
/// When <paramref name="FactoryMethod"/> is non-null, the step calls
/// <c>SwiftTypeName.FactoryMethod(args)</c> instead of <c>SwiftTypeName(args)</c>.
/// </summary>
public record AsyncConstructionStep(
    string VariableName,
    string SwiftTypeName,
    bool IsAsync,
    bool Throws,
    List<ConstructionArg> Args,
    string? FactoryMethod = null)
{
    /// <summary><see cref="VariableName"/> escaped as a BARE Swift identifier (backtick-wrapped for a
    /// Swift keyword). Use at the chain-step local declaration and any reference to it.</summary>
    public string SwiftName => NameProvider.EscapeSwiftKeyword(VariableName);
}

/// <summary>
/// An argument to a construction step. <c>ParamLabel</c> is the original Swift argument
/// label, emitted bare at the call site (a Swift keyword label needs no backticks there).
/// </summary>
public record ConstructionArg(
    string ParamLabel,
    ConstructionArgKind Kind,
    string Value);

/// <summary>
/// Kind of construction argument in an async chain step.
/// </summary>
public enum ConstructionArgKind
{
    /// <summary>Leaf value from C# (flattened parameter in Create()).</summary>
    FlattenedParam,
    /// <summary>Reference to a previous step's output variable.</summary>
    ChainReference,
    /// <summary>Field access on a previous step's output (step.fieldName).</summary>
    FieldAccess,
    /// <summary>A literal value.</summary>
    Literal,
}

/// <summary>
/// A field in the async session class.
/// </summary>
public record AsyncSessionField(string Name, string SwiftType)
{
    /// <summary><see cref="Name"/> escaped as a BARE Swift identifier (backtick-wrapped for a Swift
    /// keyword). Use at the stored-property declaration, init label/param, and ctor-call sites.</summary>
    public string SwiftName => NameProvider.EscapeSwiftKeyword(Name);
}

/// <summary>
/// A flattened parameter for the async Create function.
/// </summary>
/// <param name="DefaultValue">
/// The C# default for this parameter on the generated <c>CreateAsync</c> factory, or null when the
/// generator has no evidence of one. Only <see cref="AsyncFlatParamKind.Bool"/> honours it today,
/// and it is deliberately typed rather than a raw literal string: a default the generator invents
/// is a behavioural claim about the Swift library, so it may only come from pattern data that
/// actually knows the library's own default.
/// </param>
public record AsyncFlatParam(
    string Name,
    AsyncFlatParamKind Kind,
    string SwiftAbiType,
    string CSharpPInvokeType,
    string? SwiftConversion,
    string? CSharpConversion,
    string? BridgeTypeName = null,
    string? CSharpTypeName = null,
    string? SourceModule = null,
    bool IsObjCBridgeable = false,
    bool IsSimpleEnum = false,
    bool? DefaultValue = null,
    string? CaseFloorGuard = null,
    // A BoundEnum whose values cross by case identity, not .rawValue, and its case map
    // (SimpleEnumCrossing).
    bool CrossesAsCaseTag = false,
    SimpleEnumCaseMap? CaseMap = null)
{
    /// <summary><see cref="Name"/> escaped as a BARE C# identifier (`@`-prefixed for a C# keyword).
    /// Use at bare C# identifier sites; compound names like {Name}Ptr stay raw.</summary>
    public string CSharpName => NameProvider.EscapeForCSharpSignature(Name);

    /// <summary><see cref="Name"/> escaped as a BARE Swift identifier (backtick-wrapped for a Swift
    /// keyword). Use at bare Swift identifier sites incl. argument labels; compounds stay raw, and
    /// never inside @_cdecl symbol-name string literals.</summary>
    public string SwiftName => NameProvider.EscapeSwiftKeyword(Name);
}

/// <summary>
/// Kind of flattened async parameter.
/// </summary>
public enum AsyncFlatParamKind
{
    String,
    Bool,
    Primitive,
    BoundType,
    BoundStruct,
    BoundEnum,
}
