// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

namespace BindingsGeneration
{
    public partial class EnumHandler
    {
        /// <summary>
        /// Emits an async instance member of an enum projected as a C# enum (a method declared
        /// <c>async</c> or lifted by its global actor, or a property whose getter is) as a
        /// Task-returning extension member on the enum's extensions class, or refuses it with a report
        /// row naming what the bridge does not carry.
        /// </summary>
        /// <remarks>
        /// The receiver crosses as the enum's scalar, the value the C# enum member holds, exactly as
        /// it does for the enum's synchronous extension members; the <c>@_cdecl</c> wrapper turns it
        /// back into the case, launches a Swift task that awaits the member (on the main actor when
        /// the member is isolated to it) and hands the result to a completion callback. The scalar
        /// is a copy, so there is no receiver to retain for the length of the call. The callbacks
        /// live in the extensions class, a non-generic static class, which is what
        /// <c>[UnmanagedCallersOnly]</c> requires. The Swift and C# halves are the generic-parent
        /// async bridge's (<see cref="GenericParentAsyncBridgeEmitter"/>), with the scalar in place
        /// of a metadata-opened receiver.
        /// </remarks>
        /// <param name="asyncProperty">The property, when <paramref name="member"/> is its getter.</param>
        private void EmitSimpleEnumAsyncInstanceMember(CSharpWriter csWriter, SwiftWriter swiftWriter,
            EnumDecl enumDecl, string enumName, MethodDecl member, PropertyDecl? asyncProperty, ModuleDecl moduleDecl,
            ITypeDatabase typeDatabase, string csUnderlyingType, string swiftScalarType)
        {
            BaseDecl reported = (BaseDecl?)asyncProperty ?? member;
            // The getter as the bridge reads it: a member awaited through the property's name.
            var method = asyncProperty is null ? member : member with { IsAccessor = false };
            if (asyncProperty is not null)
                method.AsyncPropertyName = asyncProperty.Name;

            // A member lifted to async by its isolation is awaited, and from that async body Swift would
            // bind a same-named declared-async sibling that accepts the call in its place.
            if (asyncProperty is null && SwiftOverloadCallPinning.LiftedCallWinner(member, typeDatabase) is { } liftedCallWinner)
            {
                ReportCollector.RecordMemberSkipped(member, SkipReason.AmbiguousSwiftOverloadCall,
                    SwiftOverloadCallPinning.LiftedCallSkipDetail(member, liftedCallWinner));
                return;
            }

            var verdict = GenericParentAsyncBridgeEmitter.EvaluateEnumInstanceMember(method, enumDecl, typeDatabase);
            if (verdict.Plan is not { } plan || _simpleEnumEmissionContext is not { } ctx)
            {
                var refusal = verdict.Refusal ?? "An async member of an enum projected as a C# enum needs the module's emission context.";
                if (asyncProperty is not null)
                    ReportCollector.RecordMemberSkipped(asyncProperty, SkipReason.AsyncProperty, refusal);
                else
                    ReportCollector.RecordMemberSkipped(member, SkipReason.UnsupportedSignature, refusal);
                return;
            }

            var moduleName = moduleDecl.Name;
            var csName = SimpleEnumAsyncMemberName(enumDecl, member, asyncProperty);
            var hash = DeterministicHash8(member.MangledName);
            // The symbol is the Swift function's name too, so a nested enum's path is joined with
            // underscores rather than dots.
            var symbol = $"SBW_{moduleName}_{GetSwiftWrapperIdentifierPath(enumDecl)}_{(asyncProperty?.Name ?? member.Name)}_{hash}_EA";
            if (!ctx.TryAddMethodWrapperSymbol(symbol, DeclIdFactory.ForMethod(member)))
            {
                var taken = $"Async member of an enum projected as a C# enum: its wrapper symbol {symbol} is already taken.";
                if (asyncProperty is not null)
                    ReportCollector.RecordMemberSkipped(asyncProperty, SkipReason.AsyncProperty, taken);
                else
                    ReportCollector.RecordMemberSkipped(member, SkipReason.UnsupportedSignature, taken);
                return;
            }

            EmitSimpleEnumAsyncSwiftWrapper(swiftWriter, enumDecl, method, plan, symbol, swiftScalarType, moduleName, ctx);

            // C#: the callbacks and the entry point's import, then the member.
            var names = GenericParentAsyncBridgeEmitter.WriteBridgeImports(csWriter, enumDecl.SwiftTypeName.ModuleQualifiedName, "private",
                _wrapperLibName, moduleName, hash, symbol, $"PInvoke_{csName}_{hash}", plan.Arguments,
                [$"{csUnderlyingType} tag"], method.Throws, ctx);

            var parameterNames = plan.Arguments.Select(NameProvider.GetCSharpParameterName).ToList();
            var scope = new SyntheticNameScope(parameterNames.Append("self"));
            var ctName = scope.Reserve("cancellationToken");
            var locals = new GenericParentAsyncBridgeEmitter.Locals(scope);
            var publicParams = new List<string> { $"this {enumName} self" };
            publicParams.AddRange(plan.Arguments.Select((a, i) => $"{MethodClosureBridge.GetPInvokePrimitiveType(a.SwiftTypeSpec)} {parameterNames[i]}"));
            publicParams.Add($"global::System.Threading.CancellationToken {ctName} = default");

            const string read = "global::Swift.Runtime.SwiftAsyncSlotCompletion.ReadResult";
            bool isVoid = plan.Kind == GenericParentAsyncBridgeEmitter.ResultKind.Void;
            var resultType = isVoid ? "bool" : plan.CSharpResultType!;
            var reader = isVoid
                ? $"static {locals.Slot} => true"
                : $"static {locals.Slot} => {read}<{plan.CSharpResultType}>({locals.Slot})";
            var taskType = isVoid
                ? "global::System.Threading.Tasks.Task"
                : $"global::System.Threading.Tasks.Task<{resultType}>";

            XmlDocCommentEmitter.EmitMethodDocComment(csWriter, member, parameterNames, cancellationTokenName: ctName);
            EmitMemberAvailabilityAttributes(csWriter, reported, enumDecl);
            GenericParentAsyncBridgeEmitter.WriteTaskMember(csWriter,
                $"public static {taskType} {csName}({string.Join(", ", publicParams)})",
                w => EmitMemberAvailabilityGuard(w, reported, enumDecl, $"{enumName}.{csName}"),
                helperPrefix: "", retainsSwiftObjectReceiver: false,
                [SimpleEnumCaseFloors.ToNative(CaseFloorGuardOf(enumDecl, typeDatabase), csUnderlyingType, "self")],
                names, isVoid, resultType, reader, parameterNames, ctName, locals);
            csWriter.WriteLine();

            RecordExtensionMember(reported, csName, publicParams.Take(publicParams.Count - 1)
                .Append($"global::System.Threading.CancellationToken {ctName}"), symbol, typeDatabase);
            if (asyncProperty is not null)
                ReportCollector.RecordMemberEmitted(asyncProperty);
            else
                ReportCollector.RecordMemberEmitted(member);
        }

        /// <summary>
        /// The C# name of an async member on the extensions class: as the class names the member's
        /// synchronous form (<c>Get{Property}</c> for a property, the method's own name for a
        /// method), with the async suffix. A getter whose name another property of the class already
        /// spells (<c>count</c> beside <c>getCountAsync</c>) yields it, as a method colliding with a
        /// property does.
        /// </summary>
        private static string SimpleEnumAsyncMemberName(EnumDecl enumDecl, MethodDecl member, PropertyDecl? asyncProperty)
        {
            if (asyncProperty is null)
                return $"{NameProvider.ToPascalCase(member.Name)}Async";
            var baseName = NameProvider.GetPropertyBaseName(asyncProperty);
            var name = $"Get{baseName}Async";
            // The class's other properties: a static one is a C# property under its own name, an
            // instance one a Get{Name} extension method.
            var siblingNames = enumDecl.Properties
                .Where(p => !ReferenceEquals(p, asyncProperty))
                .Select(p => p.IsStatic ? NameProvider.GetPropertyBaseName(p) : $"Get{NameProvider.GetPropertyBaseName(p)}");
            return siblingNames.Contains(name, StringComparer.Ordinal)
                ? $"Get{baseName}MethodAsync"
                : name;
        }

        /// <summary>
        /// The Swift half: a <c>@_cdecl</c> entry point that turns the scalar back into the case, then
        /// launches the task awaiting the member.
        /// </summary>
        private void EmitSimpleEnumAsyncSwiftWrapper(SwiftWriter swiftWriter, EnumDecl enumDecl, MethodDecl method,
            GenericParentAsyncBridgeEmitter.Plan plan, string symbol, string swiftScalarType, string moduleName, ModuleEmissionContext ctx)
        {
            var enumQualifiedName = enumDecl.SwiftTypeName.ModuleQualifiedName;
            CancellationTaskEmitter.EmitIfNeeded(swiftWriter, moduleName, ctx);

            const string callbackType = "@convention(c) (Swift.UnsafeMutableRawPointer?, Swift.Int64) -> Swift.Void";
            const string errorCallbackType = "@convention(c) (Swift.UnsafeRawPointer?, Swift.Int, Swift.UnsafePointer<Swift.CChar>?, Swift.Int32, Swift.Int64, Swift.Int32) -> Swift.Void";
            var cdeclParams = new List<string> { $"_ callback: {callbackType}" };
            if (method.Throws)
                cdeclParams.Add($"_ errorCallback: {errorCallbackType}");
            cdeclParams.Add("_ _sbwTask: Swift.Int64");
            cdeclParams.Add("_ _sbwCancelKey: Swift.Int64");
            var memberCallArgs = new List<(string Label, string Value)>();
            for (int i = 0; i < plan.Arguments.Count; i++)
            {
                var arg = plan.Arguments[i];
                cdeclParams.Add($"_ _a{i}: {((NamedTypeSpec)arg.SwiftTypeSpec).Name}");
                memberCallArgs.Add((ClosureEmitter.GetSwiftArgLabelForCdecl(arg), $"_a{i}"));
            }
            cdeclParams.Add($"_ tag: {swiftScalarType}");

            var memberExpression = method.AsyncPropertyName is { } propertyName
                ? $"{SwiftCaseLocal}.{NameProvider.EscapeSwiftKeyword(propertyName)}"
                : SwiftOverloadCallPinning.SpellAwaitedCall(method, $"{SwiftCaseLocal}.{NameProvider.ParserNameToSwift(method)}", memberCallArgs);
            var awaited = (method.Throws ? "try await " : "await ") + memberExpression;
            bool needsMainActor = WrapperValidation.NeedsMainActorAnnotation(enumDecl, method.IsMainActorIsolated, method.IsNonisolated);
            var resultSpelling = GenericParentAsyncBridgeEmitter.SpellResultType(method.CSSignature[0].SwiftTypeSpec, enumDecl, moduleName);

            var availability = WrapperEmitterHelpers.MergeAvailability(method.AvailabilityAnnotations, enumDecl);
            swiftWriter.WriteLine();
            swiftWriter.WriteLine($"// Async member @_cdecl wrapper for {enumQualifiedName}.{method.AsyncPropertyName ?? method.Name} (enum receiver).");
            WrapperEmitterHelpers.EmitSwiftAvailability(swiftWriter, availability);
            swiftWriter.WriteLine($"@_cdecl(\"{symbol}\")");
            swiftWriter.WriteLine($"public func {symbol}({string.Join(", ", cdeclParams)}) {{");
            swiftWriter.Indent++;
            EmitTagToEnumSwitch(swiftWriter, enumDecl, enumQualifiedName, swiftScalarType);
            foreach (var line in GenericParentAsyncBridgeEmitter.BuildTaskLaunch(
                awaited, plan.Kind, resultSpelling, method.Throws, needsMainActor, moduleName, ctx))
                swiftWriter.WriteLine(line);
            swiftWriter.Indent--;
            swiftWriter.WriteLine("}");
        }
    }
}
