// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// Tests for CompletionHandlerDetector and callback-to-Task overload generation.
/// </summary>
public class CompletionHandlerDetectorTests
{
    #region CallbackShape Detection Tests

    [Fact]
    public void GetCallbackShape_VoidClosure_ReturnsVoidResult()
    {
        // () -> Void
        var closure = new ClosureTypeSpec(TupleTypeSpec.Empty, TupleTypeSpec.Empty);
        Assert.Equal(CompletionHandlerDetector.CallbackShape.VoidResult, CompletionHandlerDetector.GetCallbackShape(closure));
    }

    [Fact]
    public void GetCallbackShape_SingleParam_ReturnsSingleResult()
    {
        // (Int) -> Void
        var closure = new ClosureTypeSpec(new NamedTypeSpec("Swift.Int"), TupleTypeSpec.Empty);
        Assert.Equal(CompletionHandlerDetector.CallbackShape.SingleResult, CompletionHandlerDetector.GetCallbackShape(closure));
    }

    /// <summary>
    /// Every spelling of an optional error the closure type can arrive in. The parser reads a
    /// closure from swift-api-digester's printed name, which spells an error existential
    /// <c>any Swift.Error</c> however the source wrote it (<c>Error?</c>, <c>Swift.Error?</c>,
    /// <c>(any Error)?</c>), and the optional either as sugar or as <c>Swift.Optional&lt;…&gt;</c>.
    /// </summary>
    [Theory]
    [InlineData("((any Swift.Error)?) -> ()")]
    [InlineData("(Swift.Optional<any Swift.Error>) -> ()")]
    [InlineData("(_: (any Swift.Error)?) -> ()")]
    public void GetCallbackShape_OptionalError_ReturnsErrorOnly(string printed)
    {
        Assert.Equal(CompletionHandlerDetector.CallbackShape.ErrorOnly,
            CompletionHandlerDetector.GetCallbackShape(ParseClosure(printed)));
    }

    [Theory]
    [InlineData("(Swift.String?, (any Swift.Error)?) -> ()")]
    [InlineData("(Swift.Int?, (any Swift.Error)?) -> ()")]
    [InlineData("(TestModule.Tracked?, (any Swift.Error)?) -> ()")]
    [InlineData("(Swift.Optional<Swift.Int>, Swift.Optional<any Swift.Error>) -> ()")]
    public void GetCallbackShape_ResultAndError_ReturnsResultWithError(string printed)
    {
        Assert.Equal(CompletionHandlerDetector.CallbackShape.ResultWithError,
            CompletionHandlerDetector.GetCallbackShape(ParseClosure(printed)));
    }

    /// <summary>
    /// The error is matched as the error existential, not by a name that merely prints alike: a
    /// one-protocol composition is the same type, so it is recognized too.
    /// </summary>
    [Fact]
    public void GetCallbackShape_OptionalErrorComposition_ReturnsErrorOnly()
    {
        var composition = new ProtocolListTypeSpec();
        composition.Protocols.Add(new NamedTypeSpec("Swift.Error"), false);
        var optionalError = new NamedTypeSpec("Swift.Optional");
        optionalError.GenericParameters.Add(composition);
        var closure = new ClosureTypeSpec(optionalError, TupleTypeSpec.Empty);
        Assert.Equal(CompletionHandlerDetector.CallbackShape.ErrorOnly, CompletionHandlerDetector.GetCallbackShape(closure));
    }

    /// <summary>
    /// Look-alikes that are not an optional error: a value of some other type named <c>Error</c>,
    /// a non-optional error (an ordinary single value), an error in first position (alone or as
    /// the "result" beside a second error), and an existential of another protocol.
    /// </summary>
    [Theory]
    [InlineData("(TestModule.Error?) -> ()", CompletionHandlerDetector.CallbackShape.SingleResult)]
    [InlineData("(any Swift.Error) -> ()", CompletionHandlerDetector.CallbackShape.SingleResult)]
    [InlineData("((any TestModule.Failure)?) -> ()", CompletionHandlerDetector.CallbackShape.SingleResult)]
    [InlineData("((any Swift.Error)?, Swift.Int?) -> ()", CompletionHandlerDetector.CallbackShape.Unsupported)]
    [InlineData("(Swift.Int?, (any TestModule.Failure)?) -> ()", CompletionHandlerDetector.CallbackShape.Unsupported)]
    [InlineData("(Swift.Int, (any Swift.Error)?) -> ()", CompletionHandlerDetector.CallbackShape.Unsupported)]
    [InlineData("((any Swift.Error)?, (any Swift.Error)?) -> ()", CompletionHandlerDetector.CallbackShape.Unsupported)]
    public void GetCallbackShape_ErrorLookalikes_AreNotErrorShapes(string printed, CompletionHandlerDetector.CallbackShape expected)
    {
        Assert.Equal(expected, CompletionHandlerDetector.GetCallbackShape(ParseClosure(printed)));
    }

    /// <summary>
    /// <c>(Result&lt;T, Error&gt;) -&gt; Void</c> carries the same contract as <c>(T?, Error?)</c> in one
    /// value. Only an untyped error failure is that contract: a typed failure stays an ordinary
    /// single value.
    /// </summary>
    [Theory]
    [InlineData("(Swift.Result<Swift.Int, any Swift.Error>) -> ()", CompletionHandlerDetector.CallbackShape.ResultOrError)]
    [InlineData("(Swift.Result<TestModule.Tracked, any Swift.Error>) -> ()", CompletionHandlerDetector.CallbackShape.ResultOrError)]
    [InlineData("(Swift.Result<Swift.Int, TestModule.Failure>) -> ()", CompletionHandlerDetector.CallbackShape.SingleResult)]
    public void GetCallbackShape_ResultOfError(string printed, CompletionHandlerDetector.CallbackShape expected)
    {
        Assert.Equal(expected, CompletionHandlerDetector.GetCallbackShape(ParseClosure(printed)));
    }

    private static ClosureTypeSpec ParseClosure(string printed)
        => Assert.IsType<ClosureTypeSpec>(TypeSpecParser.Parse(printed));

    [Fact]
    public void GetCallbackShape_ThreeParams_ReturnsUnsupported()
    {
        // (Int, String, Bool) -> Void
        var args = new TupleTypeSpec(new TypeSpec[]
        {
            new NamedTypeSpec("Swift.Int"),
            new NamedTypeSpec("Swift.String")
        });
        args.Elements.Add(new NamedTypeSpec("Swift.Bool"));
        var closure = new ClosureTypeSpec(args, TupleTypeSpec.Empty);
        Assert.Equal(CompletionHandlerDetector.CallbackShape.Unsupported, CompletionHandlerDetector.GetCallbackShape(closure));
    }

    [Fact]
    public void GetCallbackShape_NonVoidReturn_ReturnsUnsupported()
    {
        // () -> Int
        var closure = new ClosureTypeSpec(TupleTypeSpec.Empty, new NamedTypeSpec("Swift.Int"));
        Assert.Equal(CompletionHandlerDetector.CallbackShape.Unsupported, CompletionHandlerDetector.GetCallbackShape(closure));
    }

    [Fact]
    public void GetCallbackShape_TwoNonOptionalParams_ReturnsUnsupported()
    {
        // (Int, String) -> Void — neither optional, doesn't match (T?, Error?) pattern
        var args = new TupleTypeSpec(new TypeSpec[] { new NamedTypeSpec("Swift.Int"), new NamedTypeSpec("Swift.String") });
        var closure = new ClosureTypeSpec(args, TupleTypeSpec.Empty);
        Assert.Equal(CompletionHandlerDetector.CallbackShape.Unsupported, CompletionHandlerDetector.GetCallbackShape(closure));
    }

    #endregion

    #region IsCompletionHandler Detection Tests

    [Fact]
    public void IsCompletionHandler_TrailingVoidClosure_ReturnsTrue()
    {
        var (methodDecl, closureParam, closureHandler) = BuildMethodWithTrailingClosure(
            isAsync: false,
            returnVoid: true,
            closureSpec: new ClosureTypeSpec(TupleTypeSpec.Empty, TupleTypeSpec.Empty));

        Assert.True(CompletionHandlerDetector.IsCompletionHandler(methodDecl, closureParam, closureHandler));
    }

    [Fact]
    public void IsCompletionHandler_AsyncMethod_ReturnsFalse()
    {
        var (methodDecl, closureParam, closureHandler) = BuildMethodWithTrailingClosure(
            isAsync: true,
            returnVoid: true,
            closureSpec: new ClosureTypeSpec(TupleTypeSpec.Empty, TupleTypeSpec.Empty));

        Assert.False(CompletionHandlerDetector.IsCompletionHandler(methodDecl, closureParam, closureHandler));
    }

    [Fact]
    public void IsCompletionHandler_NonVoidReturn_ReturnsFalse()
    {
        var (methodDecl, closureParam, closureHandler) = BuildMethodWithTrailingClosure(
            isAsync: false,
            returnVoid: false,
            closureSpec: new ClosureTypeSpec(TupleTypeSpec.Empty, TupleTypeSpec.Empty));

        Assert.False(CompletionHandlerDetector.IsCompletionHandler(methodDecl, closureParam, closureHandler));
    }

    [Fact]
    public void IsCompletionHandler_NonTrailingClosure_ReturnsFalse()
    {
        // Closure is first param, not last
        var moduleDecl = EmitterTestHelpers.CreateEmptyModule();
        var parentDecl = CreateParentDecl(moduleDecl);
        var closureSpec = new ClosureTypeSpec(TupleTypeSpec.Empty, TupleTypeSpec.Empty);

        var closureParam = new ArgumentDecl
        {
            SwiftTypeSpec = closureSpec,
            Name = "onComplete",
            PrivateName = "onComplete",
            IsInOut = false,
            IsGeneric = false,
            ParentDecl = parentDecl,
            ModuleDecl = moduleDecl
        };
        var regularParam = new ArgumentDecl
        {
            SwiftTypeSpec = new NamedTypeSpec("Swift.Int"),
            Name = "count",
            PrivateName = "count",
            IsInOut = false,
            IsGeneric = false,
            ParentDecl = parentDecl,
            ModuleDecl = moduleDecl
        };

        var csSignature = new List<ArgumentDecl>
        {
            new ArgumentDecl
            {
                SwiftTypeSpec = TupleTypeSpec.Empty,
                Name = string.Empty,
                PrivateName = string.Empty,
                IsInOut = false,
                IsGeneric = false,
                ParentDecl = parentDecl,
                ModuleDecl = moduleDecl
            },
            closureParam,
            regularParam // Closure is not last
        };

        var methodDecl = new MethodDecl
        {
            Name = "doWork",
            MangledName = "$s10TestModule8PipelineC6doWorkyySiyXEF",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = csSignature,
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = parentDecl,
            ModuleDecl = moduleDecl,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false
        };

        var typeDatabase = CreateTypeDatabase(parentDecl);
        var closureHandler = new ClosureHandler(typeDatabase);

        Assert.False(CompletionHandlerDetector.IsCompletionHandler(methodDecl, closureParam, closureHandler));
    }

    [Fact]
    public void IsCompletionHandler_NoescapeClosure_ReturnsFalse()
    {
        // Non-escaping closures (builder/DSL pattern) should not generate Task overloads
        var (methodDecl, closureParam, closureHandler) = BuildMethodWithTrailingClosure(
            isAsync: false,
            returnVoid: true,
            closureSpec: new ClosureTypeSpec(new NamedTypeSpec("TestModule.ConstraintMaker"), TupleTypeSpec.Empty),
            isEscaping: false);

        Assert.False(CompletionHandlerDetector.IsCompletionHandler(methodDecl, closureParam, closureHandler));
    }

    [Fact]
    public void IsCompletionHandler_ClosureWithReturn_ReturnsFalse()
    {
        // (Int) -> String — closure has non-void return
        var (methodDecl, closureParam, closureHandler) = BuildMethodWithTrailingClosure(
            isAsync: false,
            returnVoid: true,
            closureSpec: new ClosureTypeSpec(new NamedTypeSpec("Swift.Int"), new NamedTypeSpec("Swift.String")));

        Assert.False(CompletionHandlerDetector.IsCompletionHandler(methodDecl, closureParam, closureHandler));
    }

    #endregion

    #region Task Overload Emission Tests

    [Fact]
    public void CompletionHandler_SingleResult_EmitsInstanceTaskOverloadWithAsyncSuffix()
    {
        var csOutput = GenerateMethodWithCompletionHandler(
            new ClosureTypeSpec(new NamedTypeSpec("Swift.Int"), TupleTypeSpec.Empty));

        Assert.Contains("Async(", csOutput);
        Assert.Contains("async Task", csOutput);

        Assert.Contains("Task<", csOutput);
        Assert.Contains("tcs.TrySetResult(result)", csOutput);

        Assert.Contains("async Task<", csOutput);
        Assert.DoesNotContain("static async", csOutput);
    }

    [Fact]
    public void CompletionHandler_VoidResult_EmitsCancellableTaskWithAsynchronousContinuations()
    {
        var csOutput = GenerateMethodWithCompletionHandler(
            new ClosureTypeSpec(TupleTypeSpec.Empty, TupleTypeSpec.Empty));

        Assert.Contains("global::System.Threading.CancellationToken cancellationToken = default", csOutput);

        Assert.Contains("TaskCreationOptions.RunContinuationsAsynchronously", csOutput);

        Assert.Contains(XmlDocCommentEmitter.CompletionHandlerTokenParamText, csOutput);

        Assert.Contains("async Task ", csOutput);
        Assert.Contains("tcs.TrySetResult(true)", csOutput);
    }

    [Fact]
    public void CompletionHandler_FreeFunction_TaskOverloadIsStatic()
    {
        // A free function is emitted static on the module's holder class; its Task overload has to be
        // too, or it is an instance member no consumer calling through the type name can reach.
        var csOutput = GenerateMethodWithCompletionHandler(
            new ClosureTypeSpec(new NamedTypeSpec("Swift.Int"), TupleTypeSpec.Empty), freeFunction: true);

        Assert.Contains("static async Task<", csOutput);
    }

    [Theory]
    [InlineData("((any Swift.Error)?) -> ()")]
    [InlineData("(Swift.Optional<any Swift.Error>) -> ()")]
    public void CompletionHandler_ErrorOnly_EmitsErrorBranch(string printed)
    {
        var csOutput = GenerateMethodWithCompletionHandler(ParseClosure(printed));

        Assert.Contains("async Task LoadDataAsync(", csOutput);
        // The fault is built inside the callback, while the borrowed error is still alive, by the
        // module's helper (CompletionHandler_ErrorFault_IsTheModulesThrowingException).
        Assert.Contains("tcs.TrySetException(global::TestModule._SbwCompletionError_TestModule.FromBorrowed(err))", csOutput);
        Assert.Contains("tcs.TrySetResult(true)", csOutput);
    }

    [Theory]
    [InlineData("(Swift.Int?, (any Swift.Error)?) -> ()")]
    [InlineData("(Swift.Optional<Swift.Int>, Swift.Optional<any Swift.Error>) -> ()")]
    public void CompletionHandler_ResultWithError_EmitsErrorBranch(string printed)
    {
        var csOutput = GenerateMethodWithCompletionHandler(ParseClosure(printed));

        Assert.Contains("async Task<", csOutput);
        Assert.Contains("LoadDataAsync(", csOutput);
        Assert.Contains("tcs.TrySetException(global::TestModule._SbwCompletionError_TestModule.FromBorrowed(err))", csOutput);
        Assert.Contains("tcs.TrySetResult(result)", csOutput);
    }

    [Fact]
    public void CompletionHandler_ResultOrError_UnwrapsSuccessAndFaultsOnFailure()
    {
        var csOutput = GenerateMethodWithCompletionHandler(
            ParseClosure("(Swift.Result<Swift.Int, any Swift.Error>) -> ()"));

        // The Task carries the success value, not the Result: a failure faults it.
        // (This harness's database maps Swift.Int to Int64.)
        Assert.Contains("async Task<long> LoadDataAsync(", csOutput);
        Assert.Contains("TryGetFailure(out var err)", csOutput);
        Assert.Contains("tcs.TrySetException(global::TestModule._SbwCompletionError_TestModule.FromBorrowed(err))", csOutput);
        Assert.Contains("tcs.TrySetResult(result.Success)", csOutput);
        // The callback owns the SwiftResult and the extracted error; both are released.
        Assert.Contains("using (result)", csOutput);
        Assert.Contains("using (err)", csOutput);
    }

    [Theory]
    [InlineData("((any Swift.Error)?) -> ()")]
    [InlineData("(Swift.Int?, (any Swift.Error)?) -> ()")]
    [InlineData("(Swift.Result<Swift.Int, any Swift.Error>) -> ()")]
    public void CompletionHandler_ErrorFault_IsTheModulesThrowingException(string printed)
    {
        // A Swift error faults the Task with the exception a throwing member of the module raises
        // for it (the module's helper hands the borrowed error to the same registry, with a retain
        // of its own), not a message-only SwiftException that loses the error's type and handle.
        var ctx = new ModuleEmissionContext { ResolvedNamespace = "TestModule" };
        var csOutput = GenerateMethodWithCompletionHandler(ParseClosure(printed), emissionContext: ctx);

        Assert.Contains("tcs.TrySetException(global::TestModule._SbwCompletionError_TestModule.FromBorrowed(err))", csOutput);
        Assert.DoesNotContain("LocalizedDescription", csOutput);
        Assert.Equal(CompletionErrorExceptionEmitter.ErrorCarrier.AnyError, ctx.CompletionErrorHelperModules["TestModule"]);
    }

    [Theory]
    [InlineData("() -> ()")]
    [InlineData("(Swift.Int) -> ()")]
    public void CompletionHandler_ValueOnlyShape_DoesNotAskForTheErrorHelper(string printed)
    {
        // A handler that cannot report an error has no fault to build; asking for the helper would
        // emit its `AnyError` reader into a module that may not reference the Apple supplement.
        var ctx = new ModuleEmissionContext { ResolvedNamespace = "TestModule" };
        var csOutput = GenerateMethodWithCompletionHandler(ParseClosure(printed), emissionContext: ctx);

        Assert.Contains("LoadDataAsync(", csOutput);
        Assert.Empty(ctx.CompletionErrorHelperModules);
    }

    [Theory]
    [InlineData(false, CompletionErrorExceptionEmitter.ErrorCarrier.AnyError)]
    [InlineData(true, CompletionErrorExceptionEmitter.ErrorCarrier.AnyError)]
    [InlineData(false, CompletionErrorExceptionEmitter.ErrorCarrier.NSError)]
    [InlineData(true, CompletionErrorExceptionEmitter.ErrorCarrier.AnyError | CompletionErrorExceptionEmitter.ErrorCarrier.NSError)]
    public void CompletionErrorHelper_BuildsTheSyncThrowException_FromItsOwnRetain(
        bool withRegistry, CompletionErrorExceptionEmitter.ErrorCarrier carriers)
    {
        var ctx = new ModuleEmissionContext { ResolvedNamespace = "TestModule" };
        if (withRegistry)
        {
            ctx.ErrorRegistryModuleName = "TestModule";
            ctx.RegisterErrorTypeId("TestModule.ReviewError");
        }
        foreach (var carrier in new[] { CompletionErrorExceptionEmitter.ErrorCarrier.AnyError, CompletionErrorExceptionEmitter.ErrorCarrier.NSError })
            if (carriers.HasFlag(carrier))
                Assert.NotNull(CompletionErrorExceptionEmitter.UseHelper("TestModule", ctx, carrier));
        var output = new StringWriter();

        Assert.True(CompletionErrorExceptionEmitter.EmitCSharpIfNeeded(new CSharpWriter(output), "TestModule", "@rpath/W", ctx));
        Assert.False(CompletionErrorExceptionEmitter.EmitCSharpIfNeeded(new CSharpWriter(new StringWriter()), "TestModule", "@rpath/W", ctx));

        var cs = output.ToString();
        Assert.Contains("internal static partial class _SbwCompletionError_TestModule", cs);
        Assert.Contains("EntryPoint = \"SBW_GetErrorDescription_TestModule\"", cs);
        Assert.Contains("EntryPoint = \"SBW_ReleaseError_TestModule\"", cs);
        // The callback only lends the error: the exception owns a retain taken for it.
        Assert.Contains("global::Swift.Runtime.Arc.UnknownObjectRetain(borrowedBox)", cs);
        // A reader only for each carrier an overload hands it: a module whose overloads never see
        // an AnyError must not reference one.
        Assert.Equal(carriers.HasFlag(CompletionErrorExceptionEmitter.ErrorCarrier.AnyError),
            cs.Contains("FromBorrowed(global::Swift.Foundation.AnyError error)", StringComparison.Ordinal));
        Assert.Equal(carriers.HasFlag(CompletionErrorExceptionEmitter.ErrorCarrier.NSError),
            cs.Contains("FromBorrowed(global::Foundation.NSError error)", StringComparison.Ordinal));
        if (withRegistry)
            Assert.Contains("global::TestModule._SbwModuleErrorRegistry_TestModule.CreateSyncException(box, SBW_GetErrorDescription(box), SBW_ReleaseError)", cs);
        else
            Assert.Contains("SwiftMarshal.CreateSwiftError(", cs);
    }

    [Fact]
    public void CompletionErrorHelper_NotEmitted_WhenNoMemberAskedForIt()
    {
        var ctx = new ModuleEmissionContext { ResolvedNamespace = "TestModule" };
        var output = new StringWriter();
        Assert.False(CompletionErrorExceptionEmitter.EmitCSharpIfNeeded(new CSharpWriter(output), "TestModule", "@rpath/W", ctx));
        Assert.Equal("", output.ToString());
    }

    [Fact]
    public void CompletionHandler_ResultOfOptional_CompletesWithNullOrValue()
    {
        // `Result<Int?, Error>`: the Task carries `T?`. The success arrives as SwiftOptional<T>,
        // whose own conversion collapses `T?` to `T` for a value type (nil would read as zero), so
        // the overload branches on HasValue and reads an independent copy of the value.
        var csOutput = GenerateMethodWithCompletionHandler(
            ParseClosure("(Swift.Result<Swift.Int?, any Swift.Error>) -> ()"));

        Assert.Contains("async Task<long?> LoadDataAsync(", csOutput);
        Assert.Contains("using (var success = result.Success)", csOutput);
        Assert.Contains("if (!success.HasValue)", csOutput);
        Assert.Contains("tcs.TrySetResult(null)", csOutput);
        Assert.Contains("tcs.TrySetResult(success.Some)", csOutput);
        Assert.Contains("TryGetFailure(out var err)", csOutput);
    }

    [Theory]
    [InlineData("Swift.SwiftResult<Swift.SwiftOptional<nint>, Swift.Foundation.AnyError>", "nint?", "Optional")]
    [InlineData("global::Swift.SwiftResult<global::Swift.SwiftOptional<global::Swift.SwiftString>, global::Swift.Foundation.AnyError>", "string?", "OptionalString")]
    [InlineData("global::Swift.SwiftResult<global::Swift.SwiftOptional<global::M.Ref>, global::Swift.Foundation.AnyError>", "global::M.Ref?", "Optional")]
    [InlineData("Swift.SwiftResult<nint, Swift.Foundation.AnyError>", "nint", "Direct")]
    [InlineData("Swift.SwiftResult<Swift.SwiftString, Swift.Foundation.AnyError>", "string", "None")]
    [InlineData("Swift.SwiftResult<Swift.SwiftOptional<nint>, Swift.Foundation.AnyError>", "nint", "None")]
    public void CompletionSuccessRead_ConvertsOnlyWhatItKnows(string callbackType, string taskType, string expected)
    {
        var carrier = MethodHandler.GetSwiftResultOfAnyErrorSuccess(callbackType);
        Assert.NotNull(carrier);
        Assert.Equal(expected, MethodHandler.GetCompletionSuccessReadKind(carrier!, taskType).ToString());
    }

    [Theory]
    [InlineData("(any Swift.Error) -> ()")]
    public void CompletionHandler_OrdinaryPathBorrowedError_GetsNoTaskOverload(string printed)
    {
        // A throwing member is declined by the closure bridge and emitted by the ordinary path,
        // whose callback wraps an `any Error` non-owning over Swift's container. A Task would hand
        // that wrapper out after Swift released the error, so the overload is withheld, as the
        // bridge withholds it.
        var csOutput = GenerateMethodWithCompletionHandler(ParseClosure(printed), throwing: true);

        Assert.Contains("LoadData(", csOutput);
        Assert.DoesNotContain("LoadDataAsync(", csOutput);
    }

    [Theory]
    [InlineData("(Swift.Int) -> ()")]
    [InlineData("((any Swift.Error)?) -> ()")]
    [InlineData("(Any) -> ()")]
    public void CompletionHandler_OrdinaryPathOwnedValue_KeepsItsTaskOverload(string printed)
    {
        // The positive controls: the same ordinary-path member with a scalar value still gets one,
        // and so does the error-only shape, whose overload reads the error inside the callback, and
        // an `Any`, which the callback unboxes into a plain value of its own.
        var csOutput = GenerateMethodWithCompletionHandler(ParseClosure(printed), throwing: true);

        Assert.Contains("LoadDataAsync(", csOutput);
    }

    [Fact]
    public void CompletionHandler_BridgedErrorShape_ForwardsOnlyThePrimaryParameters()
    {
        // The closure bridge's primary form omits a defaulted parameter. The Task overload calls
        // that primary, so it must omit the parameter too: forwarding it would name a member the
        // bridge never emitted.
        var csOutput = GenerateMethodWithCompletionHandler(
            ParseClosure("((any Swift.Error)?) -> ()"), leadingDefaultedParam: true);

        var overloadStart = csOutput.IndexOf("LoadDataAsync(", StringComparison.Ordinal);
        Assert.True(overloadStart >= 0, csOutput);
        var signature = csOutput.Substring(overloadStart, csOutput.IndexOf(')', overloadStart) - overloadStart);
        Assert.DoesNotContain("limit", signature);
        Assert.Contains("CancellationToken", signature);
        // The overload's body calls the primary with the callback alone.
        Assert.Matches(@"LoadData\(\w+ =>", csOutput.Substring(overloadStart));
    }

    [Fact]
    public void CompletionHandler_BridgedBorrowedValue_GetsNoTaskOverload()
    {
        // `(any Error) -> Void` routes through the closure bridge, which lends the callback its
        // AnyError for the call only. A Task would hand the caller that error after Swift released
        // it, so the bridge offers no Task overload for the shape.
        var csOutput = GenerateMethodWithCompletionHandler(ParseClosure("(any Swift.Error) -> ()"));

        Assert.Contains("void LoadData(", csOutput);
        Assert.DoesNotContain("LoadDataAsync(", csOutput);
    }

    [Theory]
    [InlineData("((any Swift.Error)?) -> ()", false)]
    [InlineData("() -> ()", false)]
    [InlineData("((any Swift.Error)?) -> ()", true)]
    public void CompletionHandler_NativeAsyncSiblingDeclaredLater_KeepsItsName(string printed, bool twinTakesDefault)
    {
        // The type body visits the completion-handler method first, so the native async twin has
        // not been emitted yet. The Task overload must still yield the name to it, including when
        // the twin's signature differs only by an optional parameter (a call passing the shared
        // arguments would bind both equally well).
        var csOutput = GenerateMethodWithCompletionHandler(ParseClosure(printed),
            nativeAsyncSibling: twin => twinTakesDefault ? WithDefaultedParameter(twin) : twin);

        Assert.Contains("void LoadData(", csOutput);
        Assert.DoesNotContain("LoadDataAsync(", csOutput);
    }

    [Fact]
    public void CompletionHandler_NativeAsyncSiblingNotPublic_DoesNotTakeTheName()
    {
        // An async twin the interface does not make public is never bound, so it owns no name.
        var csOutput = GenerateMethodWithCompletionHandler(ParseClosure("((any Swift.Error)?) -> ()"),
            nativeAsyncSibling: twin => twin with { IsModuleInternal = true });

        Assert.Contains("LoadDataAsync(", csOutput);
    }

    private static MethodDecl WithDefaultedParameter(MethodDecl method)
    {
        var retries = new ArgumentDecl
        {
            SwiftTypeSpec = new NamedTypeSpec("Swift.Int"),
            Name = "retries",
            PrivateName = "retries",
            IsInOut = false,
            IsGeneric = false,
            HasDefaultArg = true,
            ParentDecl = method.ParentDecl,
            ModuleDecl = method.ModuleDecl
        };
        return method with { CSSignature = method.CSSignature.Append(retries).ToList() };
    }

    #endregion

    #region Completion Handler Token Contract

    /// <summary>
    /// The closure spec of each recognized shape, for the token-contract theory below. Built per
    /// case because a <see cref="ClosureTypeSpec"/> is mutated (marked escaping) by the generator helper.
    /// </summary>
    private static ClosureTypeSpec ClosureOfShape(string shape)
    {
        return shape switch
        {
            "VoidResult" => ParseClosure("() -> ()"),
            "SingleResult" => ParseClosure("(Swift.Int) -> ()"),
            "ErrorOnly" => ParseClosure("((any Swift.Error)?) -> ()"),
            "ResultWithError" => ParseClosure("(Swift.Int?, (any Swift.Error)?) -> ()"),
            "ResultOrError" => ParseClosure("(Swift.Result<Swift.Int, any Swift.Error>) -> ()"),
            _ => throw new ArgumentOutOfRangeException(nameof(shape)),
        };
    }

    [Theory]
    [InlineData("VoidResult")]
    [InlineData("SingleResult")]
    [InlineData("ErrorOnly")]
    [InlineData("ResultWithError")]
    [InlineData("ResultOrError")]
    public void CompletionHandler_TokenNeverSettlesTheTask_CompletionHandlerDoes(string shape)
    {
        // The Swift method returns nothing that could cancel it, so once it has been called the
        // token cannot reach Swift. A registration that set the Task Canceled would report
        // "nothing happened" while Swift went on and delivered a value, which was then dropped.
        // The completion handler must be the Task's only writer; the token is checked only before
        // the call.
        var csOutput = GenerateMethodWithCompletionHandler(ClosureOfShape(shape));

        Assert.Contains("Async(", csOutput);
        Assert.DoesNotContain("cancellationToken.Register(", csOutput);
        Assert.DoesNotContain("SetCanceled", csOutput);

        int preCheck = csOutput.IndexOf("cancellationToken.ThrowIfCancellationRequested();", StringComparison.Ordinal);
        int call = csOutput.IndexOf("LoadData(", preCheck + 1, StringComparison.Ordinal);
        int await_ = csOutput.IndexOf("await tcs.Task;", StringComparison.Ordinal);
        Assert.True(preCheck >= 0, "a token already cancelled at the call must cancel the Task without calling Swift");
        Assert.True(call > preCheck, "the pre-call token check must run before the Swift method is called");
        Assert.True(await_ > call, "the Task awaits the completion handler's outcome after the call");

        // The text has to sit in the token's <param> and in its own <remarks> element, not merely appear.
        Assert.Contains(
            $"/// <param name=\"cancellationToken\">{XmlDocCommentEmitter.CompletionHandlerTokenParamText}</param>", csOutput);
        Assert.Matches(
            @"/// <remarks>\s*/// " + System.Text.RegularExpressions.Regex.Escape(XmlDocCommentEmitter.CompletionHandlerTokenRemarksText) + @"\s*/// </remarks>",
            csOutput);
    }

    #endregion

    #region GetResultTypeName Tests

    [Fact]
    public void GetResultTypeName_VoidResult_ReturnsNull()
    {
        var closure = new ClosureTypeSpec(TupleTypeSpec.Empty, TupleTypeSpec.Empty);
        var typeDatabase = new TypeDatabase();
        var tch = new TypeConversionHandler(typeDatabase);
        var result = CompletionHandlerDetector.GetResultTypeName(
            closure, CompletionHandlerDetector.CallbackShape.VoidResult, typeDatabase, tch);
        Assert.Null(result);
    }

    [Fact]
    public void GetResultTypeName_ErrorOnly_ReturnsNull()
    {
        var closure = ParseClosure("((any Swift.Error)?) -> ()");
        var typeDatabase = new TypeDatabase();
        var tch = new TypeConversionHandler(typeDatabase);
        var result = CompletionHandlerDetector.GetResultTypeName(
            closure, CompletionHandlerDetector.CallbackShape.ErrorOnly, typeDatabase, tch);
        Assert.Null(result);
    }

    #endregion

    #region Completion Handler Dedup with Native Async

    [Fact]
    public void CompletionHandler_SkipsOverload_WhenNativeAsyncExists()
    {
        // When a native async method is emitted first, its projected key now includes
        // CancellationToken. The completion handler overload also includes CancellationToken
        // in its key. So both keys match → overload is skipped → no CS0111.
        // Context-based tracking: tests use default context (no parallelism)

        var moduleDecl = EmitterTestHelpers.CreateEmptyModule();
        var parentDecl = CreateParentDecl(moduleDecl);
        var typeDatabase = CreateTypeDatabase(parentDecl);

        // Emit native async method first
        var asyncMethod = new MethodDecl
        {
            Name = "presentPaymentOptions",
            MangledName = "$s10TestModule8PipelineC22presentPaymentOptionsyySo16UIViewControllerCYaKF",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                CreateAsyncReturnArg(moduleDecl, parentDecl),
                new ArgumentDecl
                {
                    SwiftTypeSpec = new NamedTypeSpec("Swift.Int"),
                    Name = "from",
                    PrivateName = "from",
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = parentDecl,
                    ModuleDecl = moduleDecl
                }
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = parentDecl,
            ModuleDecl = moduleDecl,
            Throws = true,
            IsAsync = true,
            IsSynthesizedAccessor = false
        };

        // Pre-populate EmittedProjectedSignatures with the native async method's projected key.
        // In production, HandleBaseDecl calls GetProjectedCSharpMethodKey and adds it.
        // Here we simulate that by computing the key via reflection.
        var emittedSignatures = new HashSet<string>();
        var nativeAsyncKey = InvokeGetProjectedCSharpMethodKey(asyncMethod, typeDatabase);
        emittedSignatures.Add(nativeAsyncKey);

        // Now emit a completion handler method that would produce the same Async overload
        var closureSpec = new ClosureTypeSpec(TupleTypeSpec.Empty, TupleTypeSpec.Empty);
        closureSpec.Attributes.Add(new TypeSpecAttribute("escaping"));
        var completionMethod = new MethodDecl
        {
            Name = "presentPaymentOptions",
            MangledName = "$s10TestModule8PipelineC22presentPaymentOptionsyySi_yyXEtF",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                new ArgumentDecl
                {
                    SwiftTypeSpec = TupleTypeSpec.Empty,
                    Name = string.Empty,
                    PrivateName = string.Empty,
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = parentDecl,
                    ModuleDecl = moduleDecl
                },
                new ArgumentDecl
                {
                    SwiftTypeSpec = new NamedTypeSpec("Swift.Int"),
                    Name = "from",
                    PrivateName = "from",
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = parentDecl,
                    ModuleDecl = moduleDecl
                },
                new ArgumentDecl
                {
                    SwiftTypeSpec = closureSpec,
                    Name = "completion",
                    PrivateName = "completion",
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = parentDecl,
                    ModuleDecl = moduleDecl
                }
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = parentDecl,
            ModuleDecl = moduleDecl,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false
        };

        var csOutput2 = EmitMethodWithSignatures(completionMethod, typeDatabase, emittedSignatures);
        // The completion handler Async overload should NOT be emitted (key collision with native async)
        var asyncMethodCount = csOutput2.Split('\n')
            .Count(l => l.Contains("PresentPaymentOptionsAsync(") && !l.TrimStart().StartsWith("//"));
        Assert.Equal(0, asyncMethodCount);
    }

    [Fact]
    public void CompletionHandler_EmitsOverload_WhenNoNativeAsyncConflict()
    {
        // Without a pre-existing native async with the same name,
        // the completion handler overload should be emitted normally.
        // Context-based tracking: tests use default context (no parallelism)

        var moduleDecl = EmitterTestHelpers.CreateEmptyModule();
        var parentDecl = CreateParentDecl(moduleDecl);
        var typeDatabase = CreateTypeDatabase(parentDecl);

        var closureSpec = new ClosureTypeSpec(TupleTypeSpec.Empty, TupleTypeSpec.Empty);
        closureSpec.Attributes.Add(new TypeSpecAttribute("escaping"));
        var method = new MethodDecl
        {
            Name = "loadData",
            MangledName = "$s10TestModule8PipelineC8loadDatayyXEF",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = new List<ArgumentDecl>
            {
                new ArgumentDecl
                {
                    SwiftTypeSpec = TupleTypeSpec.Empty,
                    Name = string.Empty,
                    PrivateName = string.Empty,
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = parentDecl,
                    ModuleDecl = moduleDecl
                },
                new ArgumentDecl
                {
                    SwiftTypeSpec = closureSpec,
                    Name = "completion",
                    PrivateName = "completion",
                    IsInOut = false,
                    IsGeneric = false,
                    ParentDecl = parentDecl,
                    ModuleDecl = moduleDecl
                }
            },
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = parentDecl,
            ModuleDecl = moduleDecl,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false
        };

        var emittedSignatures = new HashSet<string>();
        var csOutput = EmitMethodWithSignatures(method, typeDatabase, emittedSignatures);
        Assert.Contains("LoadDataAsync(", csOutput);
    }

    #endregion

    #region Helper Methods

    private static ArgumentDecl CreateAsyncReturnArg(ModuleDecl moduleDecl, ClassDecl parentDecl)
    {
        return new ArgumentDecl
        {
            SwiftTypeSpec = TupleTypeSpec.Empty,
            Name = string.Empty,
            PrivateName = string.Empty,
            IsInOut = false,
            IsGeneric = false,
            ParentDecl = parentDecl,
            ModuleDecl = moduleDecl
        };
    }

    private static string EmitMethodWithSignatures(MethodDecl methodDecl, TypeDatabase typeDatabase, HashSet<string> emittedSignatures)
    {
        var csStringWriter = new StringWriter();
        var swiftStringWriter = new StringWriter();
        var csWriter = new CSharpWriter(csStringWriter);
        var swiftWriter = new SwiftWriter(swiftStringWriter);

        var loggerFactory = new NullLoggerFactory();
        var conductor = new Conductor(loggerFactory);

        var handler = new MethodHandler(new NullLogger<MethodHandler>());
        var env = handler.Marshal(methodDecl, typeDatabase);

        // Inject EmittedProjectedSignatures for dedup testing
        if (env is MethodEnvironment methodEnv)
        {
            methodEnv.EmittedProjectedSignatures = emittedSignatures;
        }

        handler.Emit(csWriter, swiftWriter, env, conductor, TypeHandlerContext.Empty);

        return csStringWriter.ToString();
    }

    /// <summary>
    /// Invokes BaseHandler.GetProjectedCSharpMethodKey via reflection (private static).
    /// </summary>
    private static string InvokeGetProjectedCSharpMethodKey(MethodDecl methodDecl, ITypeDatabase typeDatabase)
    {
        var method = typeof(BaseHandler).GetMethod(
            "GetProjectedCSharpMethodKey",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        // Args: methodDecl, typeDatabase, logger, siblingPropertyNames, treatAsClosureTombstone, nameOverride.
        return (string)method!.Invoke(null, new object[] { methodDecl, typeDatabase, null!, null!, false, null! })!;
    }

    private static ClassDecl CreateParentDecl(ModuleDecl moduleDecl)
    {
        var parentDecl = new ClassDecl
        {
            Name = "Pipeline",
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.Pipeline"),
            MangledName = "$s10TestModule8PipelineCN",
            Properties = new List<PropertyDecl>(),
            Methods = new List<MethodDecl>(),
            Types = new List<TypeDecl>(),
            Operators = new List<OperatorDecl>(),
            Subscripts = new List<SubscriptDecl>(),
            GenericParameters = new List<GenericArgumentDecl>(),
            Conformances = new List<TypeConformance>(),
            ParentDecl = moduleDecl,
            ModuleDecl = moduleDecl
        };
        parentDecl.Properties.Add(new PropertyDecl
        {
            Name = "shared",
            IsStatic = true,
            HasStorage = true,
            SwiftTypeSpec = new NamedTypeSpec("TestModule.Pipeline"),
            Accessors = new List<AccessorDecl>(),
            ParentDecl = parentDecl,
            ModuleDecl = moduleDecl
        });
        moduleDecl.Types.Add(parentDecl);
        return parentDecl;
    }

    private static TypeDatabase CreateTypeDatabase(ClassDecl parentDecl)
    {
        var typeDatabase = new TypeDatabase();
        var module = new ModuleTypeDatabase("TestModule", "/fake/path");
        module.RegisterType(
            parentDecl.SwiftTypeName,
            new TypeRecord
            {
                CSharpTypeName = CSharpTypeName.FromNamespaceAndName("TestModule", "Pipeline"),
                SwiftTypeName = parentDecl.SwiftTypeName,
                MetadataAccessor = "$s10TestModule8PipelineCMa",
                Flags = TypeRecordFlags.RequiresMemoryManagement,
                Kind = TypeRecordKind.Class
            });
        typeDatabase.AddModuleDatabase(module);

        // Register Swift stdlib types in the "Swift" module (TypeDatabase looks up by module name)
        var swiftModule = new ModuleTypeDatabase("Swift", "/fake/swift");
        var intTypeName = SwiftTypeName.FromModuleQualifiedName("Swift.Int");
        swiftModule.RegisterType(intTypeName, new TypeRecord
        {
            CSharpTypeName = CSharpTypeName.FromNamespaceAndName("System", "Int64"),
            SwiftTypeName = intTypeName,
            MetadataAccessor = "$sSiMa",
            Flags = TypeRecordFlags.Frozen,
            Kind = TypeRecordKind.Struct
        });
        var stringTypeName = SwiftTypeName.FromModuleQualifiedName("Swift.String");
        swiftModule.RegisterType(stringTypeName, new TypeRecord
        {
            CSharpTypeName = CSharpTypeName.FromNamespaceAndName("Swift", "SwiftString"),
            SwiftTypeName = stringTypeName,
            MetadataAccessor = "$sSSMa",
            Flags = TypeRecordFlags.Frozen | TypeRecordFlags.RequiresMemoryManagement,
            Kind = TypeRecordKind.Struct
        });
        var optionalTypeName = SwiftTypeName.FromModuleQualifiedName("Swift.Optional");
        swiftModule.RegisterType(optionalTypeName, new TypeRecord
        {
            CSharpTypeName = CSharpTypeName.FromNamespaceAndName("Swift", "SwiftOptional"),
            SwiftTypeName = optionalTypeName,
            MetadataAccessor = "$sSqMa",
            Flags = TypeRecordFlags.Frozen,
            Kind = TypeRecordKind.Struct
        });
        var resultTypeName = SwiftTypeName.FromModuleQualifiedName("Swift.Result");
        swiftModule.RegisterType(resultTypeName, new TypeRecord
        {
            CSharpTypeName = CSharpTypeName.FromNamespaceAndName("Swift", "SwiftResult"),
            SwiftTypeName = resultTypeName,
            MetadataAccessor = "$ss6ResultOMa",
            Flags = TypeRecordFlags.Frozen | TypeRecordFlags.RequiresMemoryManagement,
            Kind = TypeRecordKind.Enum
        });
        var errorTypeName = SwiftTypeName.FromModuleQualifiedName("Swift.Error");
        swiftModule.RegisterType(errorTypeName, new TypeRecord
        {
            CSharpTypeName = CSharpTypeName.FromNamespaceAndName("Swift", "SwiftError"),
            SwiftTypeName = errorTypeName,
            MetadataAccessor = "$ss5ErrorMa",
            Flags = TypeRecordFlags.None,
            Kind = TypeRecordKind.Protocol
        });
        typeDatabase.AddModuleDatabase(swiftModule);
        return typeDatabase;
    }

    /// <summary>
    /// Builds a method with a trailing closure param and returns the components needed for detection tests.
    /// </summary>
    private static (MethodDecl methodDecl, ArgumentDecl closureParam, ClosureHandler closureHandler) BuildMethodWithTrailingClosure(
        bool isAsync,
        bool returnVoid,
        ClosureTypeSpec closureSpec,
        bool isEscaping = true)
    {
        // Mark as escaping by default (completion handlers are escaping closures)
        if (isEscaping && !closureSpec.IsEscaping)
            closureSpec.Attributes.Add(new TypeSpecAttribute("escaping"));

        var moduleDecl = EmitterTestHelpers.CreateEmptyModule();
        var parentDecl = CreateParentDecl(moduleDecl);

        var closureParam = new ArgumentDecl
        {
            SwiftTypeSpec = closureSpec,
            Name = "completion",
            PrivateName = "completion",
            IsInOut = false,
            IsGeneric = false,
            ParentDecl = parentDecl,
            ModuleDecl = moduleDecl
        };

        var returnTypeSpec = returnVoid ? (TypeSpec)TupleTypeSpec.Empty : new NamedTypeSpec("Swift.Int");
        var csSignature = new List<ArgumentDecl>
        {
            new ArgumentDecl
            {
                SwiftTypeSpec = returnTypeSpec,
                Name = string.Empty,
                PrivateName = string.Empty,
                IsInOut = false,
                IsGeneric = false,
                ParentDecl = parentDecl,
                ModuleDecl = moduleDecl
            },
            closureParam
        };

        var methodDecl = new MethodDecl
        {
            Name = "loadData",
            MangledName = "$s10TestModule8PipelineC8loadDatayyXEF",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = csSignature,
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = parentDecl,
            ModuleDecl = moduleDecl,
            Throws = false,
            IsAsync = isAsync,
            IsSynthesizedAccessor = false
        };

        var typeDatabase = CreateTypeDatabase(parentDecl);
        var closureHandler = new ClosureHandler(typeDatabase);

        return (methodDecl, closureParam, closureHandler);
    }

    /// <summary>
    /// Generates the full C# output for a method with a completion handler closure,
    /// returning the output string for assertion.
    /// </summary>
    private static string GenerateMethodWithCompletionHandler(
        ClosureTypeSpec closureSpec, bool freeFunction = false, bool leadingDefaultedParam = false,
        Func<MethodDecl, MethodDecl> nativeAsyncSibling = null, bool throwing = false,
        ModuleEmissionContext emissionContext = null)
    {
        // Mark as escaping (completion handlers are escaping closures)
        if (!closureSpec.IsEscaping)
            closureSpec.Attributes.Add(new TypeSpecAttribute("escaping"));

        // Context-based tracking: tests use default context (no parallelism)

        var moduleDecl = EmitterTestHelpers.CreateEmptyModule();
        var parentDecl = CreateParentDecl(moduleDecl);
        // A free function's parent is the module itself; it still carries MethodType.Instance.
        BaseDecl owner = freeFunction ? moduleDecl : parentDecl;

        var closureParam = new ArgumentDecl
        {
            SwiftTypeSpec = closureSpec,
            Name = "completion",
            PrivateName = "completion",
            IsInOut = false,
            IsGeneric = false,
            ParentDecl = owner,
            ModuleDecl = moduleDecl
        };

        var csSignature = new List<ArgumentDecl>
        {
            new ArgumentDecl
            {
                SwiftTypeSpec = TupleTypeSpec.Empty,
                Name = string.Empty,
                PrivateName = string.Empty,
                IsInOut = false,
                IsGeneric = false,
                ParentDecl = owner,
                ModuleDecl = moduleDecl
            },
            closureParam
        };
        if (leadingDefaultedParam)
        {
            csSignature.Insert(1, new ArgumentDecl
            {
                SwiftTypeSpec = new NamedTypeSpec("Swift.Int"),
                Name = "limit",
                PrivateName = "limit",
                IsInOut = false,
                IsGeneric = false,
                HasDefaultArg = true,
                ParentDecl = owner,
                ModuleDecl = moduleDecl
            });
        }

        var methodDecl = new MethodDecl
        {
            Name = "loadData",
            MangledName = freeFunction ? "$s10TestModule8loadDatayyXEF" : "$s10TestModule8PipelineC8loadDatayyXEF",
            MethodType = MethodType.Instance,
            IsConstructor = false,
            CSSignature = csSignature,
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = owner,
            ModuleDecl = moduleDecl,
            Throws = throwing,
            IsAsync = false,
            IsSynthesizedAccessor = false
        };

        var typeDatabase = CreateTypeDatabase(parentDecl);

        if (nativeAsyncSibling != null)
        {
            // `func loadData() async`, declared after the completion-handler form.
            var asyncTwin = nativeAsyncSibling(methodDecl with
            {
                MangledName = "$s10TestModule8PipelineC8loadDatayyYaF",
                CSSignature = csSignature.Take(1).ToList(),
                IsAsync = true,
            });
            if (owner is ClassDecl ownerClass)
                ownerClass.Methods.AddRange(new[] { methodDecl, asyncTwin });
        }

        var csStringWriter = new StringWriter();
        var swiftStringWriter = new StringWriter();
        var csWriter = new CSharpWriter(csStringWriter);
        var swiftWriter = new SwiftWriter(swiftStringWriter);

        var loggerFactory = new NullLoggerFactory();
        var conductor = new Conductor(loggerFactory);

        var handler = new MethodHandler(new NullLogger<MethodHandler>());
        var env = handler.Marshal(methodDecl, typeDatabase);
        handler.Emit(csWriter, swiftWriter, env, conductor, emissionContext == null
            ? TypeHandlerContext.Empty
            : new TypeHandlerContext(null, new(), null, EmissionContext: emissionContext));

        return csStringWriter.ToString();
    }

    #endregion
}
