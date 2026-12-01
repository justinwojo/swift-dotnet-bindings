// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

namespace BindingsGeneration
{
    internal partial class WrapperEmitter
    {
        /// <summary>
        /// Set while <see cref="TryEmitNilCapableOptionalCompanion"/> writes its body: the name of
        /// the companion's <c>out</c> parameter, which the return plan assigns instead of returning
        /// the Optional's payload.
        /// </summary>
        private string? _nilCapableValueName;

        /// <summary>
        /// True once the primary method's body was replaced by a throw (suppressed proxy or ABI
        /// floor). A companion would make the very call the primary refuses, so none is written.
        /// </summary>
        private bool _primaryBodyReplaced;

        /// <summary>
        /// Writes the nil-capable companion of a synchronous method that returns an Optional of a
        /// bare C# generic type parameter: <c>public bool Try{Name}(…, out T value)</c>.
        ///
        /// <para>
        /// The primary member's <c>T?</c> is only a nullable annotation when <c>T</c> is an
        /// unconstrained type parameter. Instantiated with a value type it is <c>T</c> itself, so a
        /// Swift <c>nil</c> reads back as <c>default(T)</c> and cannot be told from a real
        /// <c>0</c>/<c>false</c>. The primary stays exactly as it was (binary compatible); this
        /// companion is the additive surface that carries the distinction, as its <c>bool</c>.
        /// </para>
        ///
        /// <para>
        /// It is the same method body as the primary — same P/Invoke, same argument marshalling,
        /// same cleanup — emitted a second time under the companion's signature with only the return
        /// plan switched (<see cref="OptionalProjection.GetNilCapableReturnPlan"/>). The Swift side is
        /// already written and is shared, so the second body writes into a discarding Swift writer.
        /// </para>
        /// </summary>
        /// <returns>True when a companion was written.</returns>
        internal bool TryEmitNilCapableOptionalCompanion(CSharpWriter csWriter)
        {
            if (_primaryBodyReplaced || !NilCapableOptionalCompanion.Applies(_env, _genericContext))
                return false;

            var returnArg = _env.MethodDecl.CSSignature[0];
            var projection = s_projectionFactory.Project(returnArg.SwiftTypeSpec,
                _env.NewProjectionContext(isParameter: false, genericContext: _genericContext, parentTypeDecl: _env.ParentDecl as TypeDecl));
            if (projection is not OptionalProjection { IsGenericParameterOptional: true } optional
                || optional.GetNilCapableReturnPlan("_", DetermineReturnStrategy(), "_") is null)
                return false;

            var companionName = NilCapableOptionalCompanion.CompanionName(_env.CSharpMethodName);
            if (_env.ParentDecl is TypeDecl companionParent && NilCapableOptionalCompanion.IsMethodCompanionNameTaken(companionParent, companionName))
                return false;
            var valueName = NilCapableOptionalCompanion.ValueParameterName(_wrapperSignature.Parameters.Select(p => p.Name));
            var valueType = optional.InnerProjection.PublicType;

            var methodOwnParams = GetMethodOwnGenericParams();
            var genericParams = methodOwnParams.Count > 0
                ? $"<{string.Join(", ", methodOwnParams.Select(p => _env.GenericTypeMapping[p.TypeName].TypeParameter))}>"
                : "";

            csWriter.WriteLine();
            csWriter.WriteLine("/// <summary>");
            csWriter.WriteLine($"/// Nil-capable form of <c>{_env.CSharpMethodName}</c>: <see langword=\"true\"/> with the value in");
            csWriter.WriteLine($"/// <paramref name=\"{valueName}\"/> when Swift returns one, <see langword=\"false\"/> when it returns <c>nil</c>.");
            csWriter.WriteLine("/// </summary>");
            csWriter.WriteLine("/// <remarks>");
            csWriter.WriteLine($"/// <c>{_env.CSharpMethodName}</c> returns <c>{valueType}?</c>, which for a value-type");
            csWriter.WriteLine($"/// <c>{valueType}</c> is <c>{valueType}</c> itself: Swift's <c>nil</c> reads back as <c>default</c>.");
            csWriter.WriteLine("/// This member tells the two apart.");
            csWriter.WriteLine("/// </remarks>");
            AvailabilityAttributeEmitter.EmitAvailabilityAttributes(csWriter, _env.MethodDecl, _env.ParentDecl, emitObsolete: false);
            EmitSafetyObsolete(csWriter, companionName);
            EmitMainActorMemberAttribute(csWriter);

            var parameters = _wrapperSignature.ParametersStringWithoutDefaults();
            var separator = _wrapperSignature.Parameters.Count > 0 ? ", " : "";
            var staticKeyword = EmitsStatic ? "static " : "";
            csWriter.WriteLine($"public {staticKeyword}bool {companionName}{genericParams}({parameters}{separator}out {valueType} {valueName})");
            var whereClause = BuildWhereClause();
            if (!string.IsNullOrEmpty(whereClause))
                csWriter.WriteLines(whereClause);

            var arity = methodOwnParams.Count > 0 ? $"`{methodOwnParams.Count}" : "";
            _emissionContext?.RecordSwiftDeclaration(
                ModuleEmissionContext.BuildApiManifestKey(_env.MethodDecl.ParentDecl, companionName,
                    $"{companionName}(){arity}", _env.TypeDatabase,
                    new ModuleEmissionContext.EmittedApiShape(null, ModuleEmissionContext.FormatParameterPortion(
                        _wrapperSignature.ApiSurfaceParameterTypes().Append($"out {valueType}")))),
                _env.MethodDecl, _env.TypeDatabase);

            var discardingSwift = new SwiftWriter(new System.IO.StringWriter()) { IsDiscarding = true };
            _nilCapableValueName = valueName;
            try
            {
                EmitMethodBody(csWriter, discardingSwift);
            }
            finally
            {
                _nilCapableValueName = null;
            }
            return true;
        }
    }
}
