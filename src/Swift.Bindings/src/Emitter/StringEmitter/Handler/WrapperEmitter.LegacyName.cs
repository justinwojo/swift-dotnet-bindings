// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

namespace BindingsGeneration
{
    internal partial class WrapperEmitter
    {
        /// <summary>
        /// The <c>[Obsolete]</c> message on a forwarder that keeps a reduced-arity overload's old
        /// spelling (<see cref="MethodEnvironment.LegacyReducedArityCSharpName"/>).
        /// </summary>
        internal static string LegacyNameObsoleteMessage(string currentName) =>
            $"Renamed to {currentName}: every C# form of a Swift declaration now takes the name of the full declaration.";

        /// <summary>
        /// The <c>[Obsolete]</c> message on a forwarder that keeps a keyword-named protocol-extension
        /// default's old spelling (<see cref="MethodEnvironment.KeywordRenamedSwiftName"/>).
        /// </summary>
        internal static string LegacyKeywordNameObsoleteMessage(string currentName) =>
            $"Renamed to {currentName}: a Swift method named with a C# keyword takes the same C# name wherever it is bound.";

        /// <summary>
        /// The <c>[Obsolete]</c> message on a forwarder that keeps a concrete specialization's old
        /// spelling (<see cref="MethodEnvironment.CsmLegacyCSharpName"/>).
        /// </summary>
        internal static string LegacySpecializationNameObsoleteMessage(string currentName) =>
            $"Renamed to {currentName}: a concrete specialization takes the name its generic method takes.";

        /// <summary>
        /// Keeps a renamed member reachable under the names it emitted as before
        /// (<see cref="MethodEnvironment.LegacyCSharpNames"/>: a reduced-arity overload whose <c>Get</c>
        /// prefix is now decided from the full Swift declaration, or a keyword-named protocol-extension
        /// default that now takes the parser's keyword spelling): writes an obsolete forwarder
        /// under each name that calls the member
        /// this emitter just wrote, and records it in the API manifest. Call it right after
        /// <see cref="EmitMethod"/>, inside the same fragment, so a withdrawal of the member takes the
        /// forwarder with it.
        ///
        /// <para>The old spelling is given up, never contested: when another member owns the name
        /// (an emitted signature, a sibling method, property or nested type that shapes to it) no
        /// forwarder is written. <paramref name="projectedKey"/> is the member's own projected key;
        /// the forwarder's key is the same parameter list under the old name, reserved in
        /// <paramref name="emittedProjectedSignatures"/> (the type body's set, which a reduced-arity
        /// overload's own environment does not carry).</para>
        /// </summary>
        /// <returns>True when a forwarder was written.</returns>
        internal bool TryEmitLegacyNameForwarders(CSharpWriter csWriter, string projectedKey,
            HashSet<string>? emittedProjectedSignatures, Dictionary<string, int>? reservedOverloadShapes)
        {
            int paren = projectedKey.IndexOf('(');
            if (paren <= 0 || _wrapperSignature.ContainsPlaceholder)
                return false;
            if (RestatePrimary() is not { } primary)
                return false;
            // The protocol-extension closure bridge named the member from its Swift name alone
            // (ToPascalCase), not by the public method-name rules, so that is the name it had.
            var legacyNames = _env.LegacyCSharpNames;
            if (legacyNames.Count > 0 && _env.KeywordRenamedSwiftName is { } swiftName
                && _emissionContext.GetWrittenMethodDeclaration(_env.MethodDecl) != null)
                legacyNames = new[] { NameProvider.ToPascalCase(swiftName) };
            bool any = false;
            foreach (var legacyName in legacyNames)
            {
                if (!string.Equals(legacyName, primary.Name, StringComparison.Ordinal))
                    any |= TryEmitLegacyNameForwarder(csWriter, legacyName, primary, projectedKey, paren,
                        emittedProjectedSignatures, reservedOverloadShapes);
            }
            return any;
        }

        /// <summary>
        /// The member's declaration as a forwarder restates it, or null when none can. A declaration
        /// writer that wrote its own (the protocol-extension closure bridge) recorded it; otherwise it
        /// is the declaration this emitter writes, unless another writer recorded a parameter list
        /// other than that one, which leaves nothing a forwarder could restate.
        /// </summary>
        private ModuleEmissionContext.WrittenMethodDeclaration? RestatePrimary()
        {
            if (_emissionContext.GetWrittenMethodDeclaration(_env.MethodDecl) is { } written)
                return written;
            if (_env.KeywordRenamedSwiftName != null
                && _emissionContext.GetEmittedApiShape(_env.MethodDecl).ParameterPortion is { } portion
                && !string.Equals(portion, BuildEmittedParameterPortion(_requiresSwiftAsync), StringComparison.Ordinal))
                return null;

            var methodOwnParams = GetMethodOwnGenericParams();
            var genericParams = methodOwnParams.Count > 0
                ? $"<{string.Join(", ", methodOwnParams.Select(p => _env.GenericTypeMapping[p.TypeName].TypeParameter))}>"
                : "";
            var returnType = _wrapperSignature.ReturnType;
            if (_requiresSwiftAsync)
                returnType = $"Task{(_env.MethodDecl.CSSignature.First().SwiftTypeSpec.IsEmptyTuple ? "" : $"<{_wrapperSignature.ReturnType}>")}";
            else if (_env.MethodDecl.CSSignature.First().SwiftTypeSpec.IsEmptyTuple)
                returnType = "void";

            var parameters = _wrapperSignature.ParametersString();
            var arguments = _wrapperSignature.Parameters
                .Select(p => string.IsNullOrWhiteSpace(p.modifier) ? p.Name : $"{p.modifier.Trim()} {p.Name}")
                .ToList();
            var parameterNames = _wrapperSignature.Parameters.Select(p => p.Name).ToList();
            if (_requiresSwiftAsync)
            {
                parameters += $"{(_wrapperSignature.Parameters.Count > 0 ? ", " : "")}global::System.Threading.CancellationToken {CancellationTokenName} = default";
                arguments.Add(CancellationTokenName);
            }
            return new ModuleEmissionContext.WrittenMethodDeclaration(
                _env.CSharpMethodName, returnType, genericParams, parameters, arguments, parameterNames, BuildWhereClause());
        }

        private bool TryEmitLegacyNameForwarder(CSharpWriter csWriter, string legacyName,
            ModuleEmissionContext.WrittenMethodDeclaration primary, string projectedKey, int paren,
            HashSet<string>? emittedProjectedSignatures, Dictionary<string, int>? reservedOverloadShapes)
        {
            var currentName = primary.Name;
            // A parameter spelled like the member it forwards to (`_lock`) would shadow it. An
            // instance member reaches past it through `this`; a static one has nothing to reach with.
            bool shadowed = primary.ParameterNames.Contains(currentName);
            if (shadowed && EmitsStatic)
                return false;
            var legacyKey = legacyName + projectedKey.Substring(paren);
            if (emittedProjectedSignatures is not { } emitted || emitted.Contains(legacyKey))
                return false;
            if (LegacyNameClaimedBySibling(legacyName))
                return false;
            emitted.Add(legacyKey);
            OverloadAmbiguityGuard.RecordReservation(reservedOverloadShapes, legacyKey,
                _wrapperSignature.Parameters.Count(p => p.DefaultValue == null));
            var callTarget = shadowed ? $"this.{currentName}" : currentName;
            var genericParams = primary.GenericParameters;
            var returnType = primary.ReturnType;
            var parameters = primary.Parameters;
            var arguments = primary.Arguments;

            if (WrapperValidation.NeedsMainActorAnnotation(
                    _env.ParentDecl, _env.MethodDecl.IsMainActorIsolated, _env.MethodDecl.IsNonisolated))
            {
                TypeAnnotationHelper.EmitSwiftMainActorMemberRemarks(csWriter);
                TypeAnnotationHelper.EmitSwiftMainActorMemberAttribute(csWriter);
            }
            AvailabilityAttributeEmitter.EmitAvailabilityAttributes(
                csWriter, _env.MethodDecl, _env.ParentDecl, emitObsolete: false);

            bool producesThrow = NativeIntOverloadEmitter.ForwardsToProduceThrowPrimary(_env);
            if (producesThrow)
                EmitSuppressedProxyReadPoison(csWriter);
            else
                csWriter.WriteLine($"[Obsolete(\"{UnsupportedSwiftTypeSupport.EscapeStringLiteral(_env.CsmLegacyCSharpName != null ? LegacySpecializationNameObsoleteMessage(currentName) : _env.KeywordRenamedSwiftName == null ? LegacyNameObsoleteMessage(currentName) : LegacyKeywordNameObsoleteMessage(currentName))}\")]");
            csWriter.WriteLine("[global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]");

            // The forwarder is not virtual, so a derived class's forwarder of the same name hides its
            // base's. Both call the virtual member they stand for, so either reaches the override.
            bool hides = _env.ParentDecl is ClassDecl { DirectSuperclassName: not null };
            if (hides)
                csWriter.WriteLine(ObjCInheritedMemberSurface.SuppressHidingWarnings);
            var staticKeyword = EmitsStatic ? "static " : "";
            var accessModifier = NameProvider.GetAccessModifier(_env.MethodDecl.IsSynthesizedAccessor);
            csWriter.WriteLine($"{accessModifier} {staticKeyword}{returnType} {legacyName}{genericParams}({parameters})");
            if (hides)
                csWriter.WriteLine(ObjCInheritedMemberSurface.RestoreHidingWarnings);
            var whereClause = primary.WhereClause;
            if (!string.IsNullOrEmpty(whereClause))
                csWriter.WriteLines(whereClause);
            csWriter.Indent++;
            csWriter.WriteLine(producesThrow
                ? $"=> throw new NotSupportedException(\"{ProxySuppressedMessage}\");"
                : $"=> {callTarget}{genericParams}({string.Join(", ", arguments)});");
            csWriter.Indent--;
            csWriter.WriteLine();

            var shape = _emissionContext.GetEmittedApiShape(_env.MethodDecl);
            var manifestKey = ModuleEmissionContext.BuildApiManifestKey(
                _env.MethodDecl.ParentDecl, legacyName, legacyKey, _env.TypeDatabase,
                new ModuleEmissionContext.EmittedApiShape(legacyName, shape.ParameterPortion));
            _emissionContext.RecordApiManifestEntry(manifestKey, _env.EmissionSymbol);
            _emissionContext.RecordSwiftDeclaration(manifestKey, _env.MethodDecl.NamingDeclaration, _env.TypeDatabase,
                forwardsTo: currentName + (shape.ParameterPortion ?? projectedKey.Substring(paren)),
                forwarderKind: SwiftDeclarationMapEmitter.RenamedForwarder);
            return true;
        }

        /// <summary>
        /// True when a sibling of the member already shapes to <paramref name="legacyName"/>: a
        /// method other than the member's own declaration whose C# name is that spelling, or a
        /// property or nested type of that name, in the member's type or a class it inherits from. The old spelling is a courtesy and never takes a
        /// name from a member a Swift declaration owns, whatever the declaration order. An <c>@_spi</c>
        /// declaration owns nothing: the binding never emits it, not even as a tombstone.
        /// </summary>
        private bool LegacyNameClaimedBySibling(string legacyName)
        {
            var own = _env.MethodDecl.NamingDeclaration;
            IEnumerable<MethodDecl> methods;
            IEnumerable<string> otherNames;
            switch (_env.MethodDecl.ParentDecl)
            {
                case TypeDecl type:
                    methods = type.Methods;
                    otherNames = type.Properties.Where(p => !p.IsSpiProtected).Select(p => p.Name)
                        .Concat(type.Types.Where(t => !t.IsSpiProtected).Select(t => t.Name));
                    break;
                case ModuleDecl module:
                    methods = module.Methods;
                    otherNames = module.Properties.Where(p => !p.IsSpiProtected).Select(p => p.Name);
                    break;
                default:
                    return true;
            }
            if (otherNames.Any(n => string.Equals(NameProvider.ToPascalCase(n), legacyName, StringComparison.Ordinal)))
                return true;
            // A member may not take its enclosing type's name (CS0542).
            if (string.Equals(NameProvider.GetEnclosingTypeCollisionName(_env.MethodDecl.ParentDecl as TypeDecl), legacyName, StringComparison.Ordinal))
                return true;
            if (_env.SiblingPropertyNames?.Contains(legacyName) == true)
                return true;
            // A class inherits its ancestors' members: a forwarder of a base's member name would hide
            // that member and send a call through the derived type somewhere else.
            for (var ancestor = (_env.MethodDecl.ParentDecl as ClassDecl)?.ResolvedSuperclass; ancestor != null; ancestor = ancestor.ResolvedSuperclass)
            {
                methods = methods.Concat(ancestor.Methods);
                if (ancestor.Properties.Any(p => !p.IsSpiProtected && string.Equals(NameProvider.ToPascalCase(p.Name), legacyName, StringComparison.Ordinal)))
                    return true;
            }
            foreach (var method in methods)
            {
                if (ReferenceEquals(method, own) || method.IsAccessor || method.IsConstructor || method.IsSpiProtected)
                    continue;
                // A concrete specialization's former name sits beside overloads of other parameter
                // counts, as it did before it was renamed; only one it can share a signature with holds it.
                if (_env.CsmLegacyCSharpName != null && !ConcreteProtocolSpecializationEmitter.ParameterCountsOverlap(own, method))
                    continue;
                var name = NameProvider.GetPublicMethodName(PublicMethodNameContext.ForMethod(method, _env.SiblingPropertyNames));
                if (string.Equals(name, legacyName, StringComparison.Ordinal))
                    return true;
            }
            return false;
        }
    }
}
