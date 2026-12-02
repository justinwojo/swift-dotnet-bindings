// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

namespace BindingsGeneration
{
    public partial class EnumHandler
    {
        /// <summary>
        /// Binds the initializers of an enum bound as a C# enum. A C# enum cannot declare a
        /// constructor, so each initializer becomes a static factory on the enum's extension class,
        /// named as a struct's recovered initializers are: <c>Create</c> for an initializer,
        /// <c>TryCreate(…, out E)</c> for a failable one, and <c>CreateWith{Labels}</c> /
        /// <c>TryCreateWith{Labels}</c> for the labelled members of a family whose C# parameter lists
        /// coincide (the bare name belongs to the member whose parameters carry no labels). A
        /// <c>@_cdecl</c> wrapper calls the initializer and hands back the case's scalar.
        /// <para>
        /// Bound here are synchronous, non-throwing initializers whose parameters are scalars,
        /// <c>Bool</c>, <c>String</c> or the enum itself. The others keep their skipped row
        /// (<see cref="RecordEnumInitializers"/>): a throwing initializer needs an error route the
        /// extension class does not carry.
        /// </para>
        /// </summary>
        /// <returns>The initializers bound, which <see cref="RecordEnumInitializers"/> leaves alone.</returns>
        private List<MethodDecl> EmitSimpleEnumInitializers(CSharpWriter csWriter, SwiftWriter swiftWriter,
            EnumDecl enumDecl, string enumName, bool isNestedEnum, ModuleDecl moduleDecl, ITypeDatabase typeDatabase,
            TypeHandlerContext context, MethodDecl? rawValueInitializer, bool rawValueHelpersAskSwift)
        {
            var bound = new List<MethodDecl>();
            var emissionContext = context.GetEmissionContext();
            if (!rawValueHelpersAskSwift || emissionContext == null || !WrapperValidation.IsXCFrameworkMode(typeDatabase))
                return bound;

            var candidates = enumDecl.Methods
                .Where(m => m.IsConstructor && !m.IsAsync && !m.Throws && !m.IsModuleInternal && !m.IsSpiProtected
                    && !ReferenceEquals(m, rawValueInitializer)
                    && InitializerParameters(m).All(p => !p.IsInOut
                        && (IsSimpleEnumParam(p.SwiftTypeSpec, enumDecl) || GetSimpleParamType(p.SwiftTypeSpec, typeDatabase) != null)))
                .ToList();
            if (candidates.Count == 0)
                return bound;

            var csUnderlyingType = GetCSharpEnumUnderlyingType(enumDecl.RawValueTypeName);
            var swiftScalarType = GetSwiftScalarType(csUnderlyingType);
            var extensionsClassName = isNestedEnum ? GetFlattenedExtensionClassName(enumDecl, typeDatabase) : $"{enumName}Extensions";
            var typeReference = isNestedEnum ? GetQualifiedEnumName(enumDecl, typeDatabase) : enumName;
            _wrapperLibName = typeDatabase.AsyncLibraryName ?? typeDatabase.GetLibraryPath(moduleDecl.Name);
            _simpleEnumEmissionContext = emissionContext;
            _simpleEnumExtensionsClassName = extensionsClassName;

            // The extension class's other static members a factory must not shadow.
            var occupiedNames = new HashSet<string>(
                enumDecl.Methods.Where(m => !m.IsConstructor && m.MethodType == MethodType.Static)
                    .Select(m => NameProvider.ToPascalCase(m.Name))
                    .Concat(enumDecl.Properties.Where(p => p.IsStatic).Select(p => NameProvider.GetPropertyBaseName(p))),
                StringComparer.Ordinal);
            var names = AssignInitializerFactoryNames(candidates, enumDecl, typeDatabase);

            var bufferSw = new System.IO.StringWriter();
            var bufferWriter = new CSharpWriter(bufferSw) { Indent = isNestedEnum ? 2 : csWriter.Indent + 1 };
            foreach (var init in candidates)
            {
                var factoryName = names[init];
                if (factoryName == null || occupiedNames.Contains(factoryName))
                {
                    var collision = factoryName == null
                        ? "its C# parameter list coincides with another initializer's and its labels cannot tell the two apart"
                        : $"a static member of the enum already projects to '{factoryName}'";
                    ReportCollector.RecordMemberSkipped(init, SkipReason.DuplicateSignature,
                        $"Swift initializer '{SwiftInitializerName(init)}' is not bound: {collision}.");
                    bound.Add(init);
                    continue;
                }

                var owner = FragmentOwners.ForDecl(init);
                using var csScope = bufferWriter.BeginFragment(owner);
                using var swiftScope = swiftWriter.BeginFragment(owner);
                EmissionSeam.Guard(init, RecoveryScope.LeafApi, enumDecl, () =>
                    EmitSimpleEnumInitializer(bufferWriter, swiftWriter, enumDecl, typeReference, init, factoryName,
                        moduleDecl, typeDatabase, csUnderlyingType, swiftScalarType));
                bound.Add(init);
            }

            var content = bufferSw.ToString();
            if (string.IsNullOrWhiteSpace(content))
                return bound;
            if (isNestedEnum)
            {
                var deferredSw = new System.IO.StringWriter();
                var deferredWriter = new CSharpWriter(deferredSw) { Indent = 1 };
                WriteExtensionsClass(deferredWriter, extensionsClassName, content, bufferWriter);
                emissionContext.AddDeferredEnumExtensionClass(deferredSw.ToString());
            }
            else
            {
                WriteExtensionsClass(csWriter, extensionsClassName, content, bufferWriter);
            }
            return bound;
        }

        private static void WriteExtensionsClass(CSharpWriter writer, string className, string content, CSharpWriter contentWriter)
        {
            writer.WriteLine($"public static partial class {className}");
            writer.WriteLine("{");
            writer.WriteAbsorbing(content, contentWriter);
            writer.WriteLine("}");
            writer.WriteLine();
        }

        private static List<ArgumentDecl> InitializerParameters(MethodDecl init)
            => init.CSSignature.Skip(1).Where(a => a.Name != "self").ToList();

        /// <summary>
        /// The factory name of each initializer, or null for one a family cannot name apart. Failable
        /// and plain initializers name separately: the trailing <c>out</c> parameter keeps a
        /// <c>TryCreate</c> from colliding with a <c>Create</c>.
        /// </summary>
        private static Dictionary<MethodDecl, string?> AssignInitializerFactoryNames(
            List<MethodDecl> inits, EnumDecl enumDecl, ITypeDatabase typeDatabase)
        {
            var names = new Dictionary<MethodDecl, string?>(ReferenceEqualityComparer.Instance);
            foreach (var family in inits.GroupBy(m => (m.IsFailable, Key: string.Join(",", InitializerParameters(m)
                .Select(p => IsSimpleEnumParam(p.SwiftTypeSpec, enumDecl) ? "enum" : GetSimpleParamType(p.SwiftTypeSpec, typeDatabase))))))
            {
                var stem = family.Key.IsFailable ? "TryCreate" : "Create";
                var members = family.ToList();
                if (members.Count == 1)
                {
                    names[members[0]] = stem;
                    continue;
                }
                var taken = new HashSet<string>(StringComparer.Ordinal);
                var unlabelled = members.Where(m => BaseHandler.BuildFactoryLabelSuffix(m).Length == 0).ToList();
                foreach (var member in members)
                {
                    var suffix = BaseHandler.BuildFactoryLabelSuffix(member);
                    string? name = suffix.Length > 0 ? $"{stem}With{suffix}" : unlabelled.Count == 1 ? stem : null;
                    names[member] = name != null && taken.Add(name) ? name : null;
                }
            }
            return names;
        }

        private void EmitSimpleEnumInitializer(CSharpWriter csWriter, SwiftWriter swiftWriter, EnumDecl enumDecl,
            string enumName, MethodDecl init, string factoryName, ModuleDecl moduleDecl, ITypeDatabase typeDatabase,
            string csUnderlyingType, string swiftScalarType)
        {
            var moduleName = moduleDecl.Name;
            var paramDecls = InitializerParameters(init);
            bool failable = init.IsFailable;
            var csParams = paramDecls
                .Select(p => $"{(IsSimpleEnumParam(p.SwiftTypeSpec, enumDecl) ? enumName : GetSimpleParamType(p.SwiftTypeSpec, typeDatabase))} {NameProvider.GetCSharpParameterName(p)}")
                .ToList();

            var wrapperSymbol = $"SBW_{moduleName}_{GetSwiftWrapperIdentifierPath(enumDecl)}_init_{DeterministicHash8(init.MangledName)}";
            _simpleEnumEmissionContext?.TryAddMethodWrapperSymbol(wrapperSymbol, DeclIdFactory.ForMethod(init));
            EmitSimpleEnumInitializerSwiftWrapper(swiftWriter, enumDecl, init, paramDecls, wrapperSymbol, swiftScalarType, moduleName);
            var mainActor = TypeAnnotationHelper.NeedsMainActorSurfacing(enumDecl, init.IsMainActorIsolated, init.IsNonisolated);

            var scope = new SyntheticNameScope(paramDecls.Select(NameProvider.GetCSharpParameterName));
            var resultName = scope.Mint("result");
            var foundName = scope.Mint("__found");
            var memberArgs = PlanMemberArguments(paramDecls, enumDecl, typeDatabase, csUnderlyingType, scope);
            var pinvokeName = $"PInvoke_{factoryName}_{DeterministicHash8(init.MangledName)}";

            XmlDocCommentEmitter.EmitDocComment(csWriter, init);
            TypeAnnotationHelper.EmitMainActorMemberHeader(csWriter, mainActor);
            EmitMemberAvailabilityAttributes(csWriter, init, enumDecl);
            var declaredParams = failable ? csParams.Append($"out {enumName} {resultName}").ToList() : csParams;
            csWriter.WriteLine(failable
                ? $"public static unsafe bool {factoryName}({string.Join(", ", declaredParams)})"
                : $"public static {enumName} {factoryName}({string.Join(", ", csParams)})");
            csWriter.WriteLine("{");
            csWriter.Indent++;
            TypeAnnotationHelper.EmitMainActorGuard(csWriter, mainActor);
            EmitMemberAvailabilityGuard(csWriter, init, enumDecl, $"{enumName}.{factoryName}");
            if (failable)
            {
                // The wrapper reports through the flag whether the initializer produced a case.
                csWriter.WriteLine($"byte {foundName} = 0;");
                var callArgs = memberArgs.CallArgs.Append($"&{foundName}");
                WritePinnedNativeCall(csWriter, memberArgs, () =>
                    csWriter.WriteLine($"{resultName} = ({enumName}){pinvokeName}({string.Join(", ", callArgs)});"));
                csWriter.WriteLine($"return {foundName} != 0;");
            }
            else
            {
                WritePinnedNativeCall(csWriter, memberArgs, () => WriteNativeCallReturn(
                    csWriter, returnsVoid: false, returnsEnum: true, enumName, $"{pinvokeName}({string.Join(", ", memberArgs.CallArgs)})"));
            }
            csWriter.Indent--;
            csWriter.WriteLine("}");
            csWriter.WriteLine();

            var pinvokeParams = failable ? memberArgs.PInvokeParams.Append("byte* found").ToList() : memberArgs.PInvokeParams;
            var unsafeModifier = failable || memberArgs.Utf8Pins.Count > 0 ? "unsafe " : "";
            csWriter.WriteLine($"[global::System.Runtime.InteropServices.LibraryImport(\"{_wrapperLibName}\", EntryPoint = \"{wrapperSymbol}\")]");
            csWriter.WriteLine($"private static {unsafeModifier}partial {csUnderlyingType} {pinvokeName}({PInvokeEmitHelper.DeduplicateCSharpParamNames(string.Join(", ", pinvokeParams))});");
            csWriter.WriteLine();

            RecordExtensionMember(init, factoryName, declaredParams, wrapperSymbol, typeDatabase);
            ReportCollector.RecordMemberEmitted(init);
        }

        private void EmitSimpleEnumInitializerSwiftWrapper(SwiftWriter swiftWriter, EnumDecl enumDecl, MethodDecl init,
            List<ArgumentDecl> paramDecls, string wrapperSymbol, string swiftScalarType, string moduleName)
        {
            var enumQualifiedName = enumDecl.SwiftTypeName.ModuleQualifiedName;
            var siblings = CdeclParamMapper.CollectSiblingBindingNames(paramDecls);
            var swiftParams = new List<string>();
            var callArgs = new List<string>();
            foreach (var param in paramDecls)
            {
                bool isEnumParam = IsSimpleEnumParam(param.SwiftTypeSpec, enumDecl);
                var rawLabel = !string.IsNullOrEmpty(param.PrivateName) ? param.PrivateName : param.Name;
                var binding = NameProvider.EscapeReservedSwiftWrapperLabel(rawLabel, CdeclParamMapper.ExcludeSelf(siblings, rawLabel));
                var swiftType = isEnumParam ? swiftScalarType : GetSwiftParamType(param.SwiftTypeSpec, moduleName);
                swiftParams.Add(IsStringParam(param.SwiftTypeSpec)
                    ? Utf8StringCdeclParams(StripSwiftBackticks(binding))
                    : $"_ {binding}: {swiftType}");

                var argExpr = binding;
                if (isEnumParam)
                    argExpr = EmitEnumParamConversion(enumDecl, enumQualifiedName, swiftScalarType, argExpr);
                else if (IsStringParam(param.SwiftTypeSpec))
                    argExpr = Utf8StringCdeclArgument(StripSwiftBackticks(argExpr));
                var label = NameProvider.IsGeneratedArgName(param.Name) ? "" : $"{NameProvider.StripCSharpKeywordPrefix(param.Name)}: ";
                callArgs.Add($"{label}{argExpr}");
            }
            // The success flag's binding never meets a parameter's.
            var foundBinding = "_sbwFound";
            while (siblings.Contains(foundBinding))
                foundBinding = "_" + foundBinding;
            if (init.IsFailable)
                swiftParams.Add($"_ {foundBinding}: Swift.UnsafeMutablePointer<Swift.UInt8>");

            WrapperEmitterHelpers.EmitSwiftAvailability(swiftWriter, WrapperEmitterHelpers.MergeAvailability(init.AvailabilityAnnotations, enumDecl));
            WrapperEmitterHelpers.EmitMainActorIfNeeded(swiftWriter, enumDecl, init.IsMainActorIsolated, init.IsNonisolated);
            swiftWriter.WriteLine($"@_cdecl(\"{wrapperSymbol}\")");
            swiftWriter.WriteLine($"public func _sbw_{GetSwiftWrapperIdentifierPath(enumDecl)}_init_{DeterministicHash8(init.MangledName)}({string.Join(", ", swiftParams)}) -> {swiftScalarType} {{");
            swiftWriter.Indent++;
            var call = $"{enumQualifiedName}({string.Join(", ", callArgs)})";
            if (init.IsFailable)
            {
                swiftWriter.WriteLine($"guard let result = {call} else {{ {foundBinding}.pointee = 0; return 0 }}");
                swiftWriter.WriteLine($"{foundBinding}.pointee = 1");
            }
            else
            {
                swiftWriter.WriteLine($"let result = {call}");
            }
            EmitEnumToTagSwitch(swiftWriter, enumDecl, enumQualifiedName, "result", swiftScalarType,
                unnamedCaseStatement: "Swift.fatalError(\"[SwiftBindings] The initializer produced a case the binding cannot name\")");
            swiftWriter.Indent--;
            swiftWriter.WriteLine("}");
            swiftWriter.WriteLine();
        }
    }
}
