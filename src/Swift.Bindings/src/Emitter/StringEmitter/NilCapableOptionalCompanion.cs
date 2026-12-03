// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

namespace BindingsGeneration;

/// <summary>
/// The additive nil-capable surface beside a member whose C# type is <c>T?</c> for a bare generic
/// type parameter <c>T</c>.
///
/// <para>
/// For an unconstrained <c>T</c>, C#'s <c>T?</c> is a nullable annotation and nothing more:
/// instantiated with a value type it is <c>T</c>, so Swift's <c>nil</c> reads back as
/// <c>default(T)</c> and a setter cannot express <c>nil</c> at all. The existing member keeps its
/// signature (binary compatible) and its reference-type behaviour; the companions carry the
/// distinction explicitly:
/// </para>
/// <list type="bullet">
/// <item>a method <c>T? Name(…)</c> gets <c>bool TryName(…, out T value)</c>;</item>
/// <item>a property <c>T? Name { get; set; }</c> gets <c>bool TryGetName(out T value)</c> and, when
/// settable, <c>void SetName(SwiftOptional&lt;T&gt; value)</c>;</item>
/// <item>an async method or getter returning <c>T?</c> gets <c>Task&lt;(bool HasValue, T Value)&gt;
/// TryNameAsync(…)</c> (see <see cref="GenericParentAsyncBridgeEmitter"/>).</item>
/// </list>
/// </summary>
internal static class NilCapableOptionalCompanion
{
    /// <summary>The companion of method <paramref name="csharpName"/>.</summary>
    internal static string CompanionName(string csharpName) => "Try" + csharpName;

    /// <summary>The reading companion of property <paramref name="propertyName"/>.</summary>
    internal static string PropertyGetterName(string propertyName) => "TryGet" + propertyName;

    /// <summary>The writing companion of property <paramref name="propertyName"/>.</summary>
    internal static string PropertySetterName(string propertyName) => "Set" + propertyName;

    /// <summary>
    /// True when a member or nested type of <paramref name="parent"/> could already project to
    /// <paramref name="companionName"/>: the companion is then left out rather than risk a clash
    /// with a name Swift declared. Compared case-insensitively on the Swift names, which over-reports
    /// (it ignores labels and renames) on purpose: a missing companion costs a convenience, a
    /// clashing one costs the build. An enum's cases count too: each available case with a payload
    /// is read by <c>TryGet{Case}(out …)</c> under the case's C# name, which keeps it (members yield
    /// to it), so a property named like a payload case (<c>case value(Value)</c> beside
    /// <c>var value: Value?</c>) leaves its reading companion to the case's reader.
    /// </summary>
    internal static bool IsNameTaken(TypeDecl parent, string companionName)
        => parent.Methods.Any(m => Same(m.Name, companionName) || Same(m.Name + "Async", companionName))
            || parent.Properties.Any(p => Same(p.Name, companionName))
            || parent.Types.Any(t => Same(t.Name, companionName))
            || parent is EnumDecl enumDecl && IsCaseMemberName(enumDecl, companionName);

    /// <summary>
    /// True when an available case of <paramref name="enumDecl"/> is named <paramref name="name"/>,
    /// or its reader is: the reader <c>EnumHandler</c> emits for each unambiguous payload case,
    /// <c>TryGet</c> and the case's C# name. An unavailable case emits no member at all.
    /// </summary>
    private static bool IsCaseMemberName(EnumDecl enumDecl, string name)
    {
        var caseNameMap = NameProvider.ComputeCaseNameMap(enumDecl.Cases);
        return enumDecl.Cases.Any(c =>
        {
            if (c.IsUnavailable)
                return false;
            var caseName = NameProvider.GetCaseName(c, caseNameMap);
            return Same(c.Name, name) || Same(caseName, name)
                || c.HasAssociatedValues && !enumDecl.HasAmbiguousCaseSymbol(c)
                    && Same("TryGet" + caseName, name);
        });
    }

    /// <summary>
    /// <see cref="IsNameTaken"/> for a method's companion, which also yields to the reading
    /// companion a property of the same type may get: a method <c>getCurrent()</c> and a property
    /// <c>current</c> would both claim <c>TryGetCurrent</c>, and the property keeps it. Only a
    /// property of type <c>Optional</c> of the type's own generic parameter gets that companion,
    /// under the property's C# name: its base name, or that name moved away from a collision
    /// (<see cref="NameCollisionPolicy.ResolveMemberValueName"/>: <c>CurrentValue</c>,
    /// <c>CurrentValue2</c>, …), so each of those yields.
    /// </summary>
    internal static bool IsMethodCompanionNameTaken(TypeDecl parent, string companionName)
    {
        if (IsNameTaken(parent, companionName))
            return true;
        const string prefix = "TryGet";
        if (!companionName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return false;
        var rest = companionName[prefix.Length..];
        var parentGenerics = parent.GenericParameters.Select(g => g.TypeName).ToHashSet(StringComparer.Ordinal);
        return parent.Properties.Any(p =>
            p.SwiftTypeSpec is NamedTypeSpec { Name: "Swift.Optional", GenericParameters.Count: 1 } optional
            && optional.GenericParameters[0] is NamedTypeSpec { GenericParameters.Count: 0, InnerType: null } wrapped
            && parentGenerics.Contains(wrapped.Name)
            && IsPropertyName(rest, NameProvider.GetPropertyBaseName(p)));

        static bool IsPropertyName(string candidate, string baseName)
        {
            if (string.Equals(candidate, baseName, StringComparison.OrdinalIgnoreCase))
                return true;
            var renamed = baseName + NameCollisionPolicy.MemberValueSuffix;
            return candidate.StartsWith(renamed, StringComparison.OrdinalIgnoreCase)
                && candidate[renamed.Length..].All(char.IsAsciiDigit);
        }
    }

    private static bool Same(string? swiftName, string name) =>
        swiftName != null && string.Equals(swiftName, name, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The name of the companion's <c>out</c> parameter: <c>value</c>, or the first suffixed
    /// spelling no other parameter of the member already uses.
    /// </summary>
    internal static string ValueParameterName(IEnumerable<string> existing)
    {
        var taken = new HashSet<string>(existing, StringComparer.Ordinal);
        var name = "value";
        for (int i = 1; taken.Contains(name); i++)
            name = $"value{i}";
        return name;
    }

    /// <summary>
    /// True when <paramref name="spec"/> is <c>Optional&lt;P&gt;</c> for a bare generic type
    /// parameter <c>P</c> in scope of <paramref name="genericContext"/>.
    /// </summary>
    internal static bool IsGenericParameterOptional(TypeSpec spec, GenericContext? genericContext)
        => spec is NamedTypeSpec { Name: "Swift.Optional", GenericParameters.Count: 1 } opt
            && opt.GenericParameters[0] is NamedTypeSpec { GenericParameters.Count: 0, InnerType: null } inner
            && genericContext?.TryResolve(inner.Name, out _) == true;

    /// <summary>
    /// True when a synchronous public method returns an Optional of a bare generic type parameter
    /// through the projection return path, so <see cref="WrapperEmitter.TryEmitNilCapableOptionalCompanion"/>
    /// can emit its companion.
    /// </summary>
    internal static bool Applies(MethodEnvironment env, GenericContext? genericContext)
    {
        var method = env.MethodDecl;
        if (method.IsAsync || method.IsAccessor || method.IsConstructor || method.IsSynthesizedAccessor
            || env.InitFactoryName != null)
            return false;
        var returnArg = method.CSSignature[0];
        return IsGenericParameterOptional(returnArg.SwiftTypeSpec, genericContext)
            && MethodMarshalPlanBuilder.ReturnAppliesProjection(env, returnArg, requiresSwiftAsync: false);
    }
}
