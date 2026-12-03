// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Swift.Analyzers;

/// <summary>
/// Roslyn analyzer that warns when consumer code overrides a member of a class bound from Swift.
/// <para>
/// A bound Swift class's <c>open</c> instance members are <c>virtual</c> in C# (as is a <c>public</c>
/// member that a subclass in the same Swift module overrides, since that subclass's projection needs
/// the slot), so a C# subclass can override them, and C# callers reach the override. Every other
/// member is non-virtual, so overriding it is a compile error (CS0506) and never reaches this
/// analyzer. Swift code never calls the C# override: the binding calls into Swift,
/// and when Swift itself calls the member (an <c>open</c> hook such as a clone or lifecycle
/// callback), Swift dispatches through its own class hierarchy, where the C# subclass does not
/// exist. Subclassing a bound class to customise what the Swift library does therefore compiles
/// and silently has no effect on the library.
/// </para>
/// <para>
/// A bound class is one that names <c>Swift.Runtime.ISwiftObject</c> in its own base list: the
/// generator writes that on every class it emits (derived classes repeat it to re-implement the
/// interface's static members), and a consumer's subclass inherits it instead. The diagnostic fires
/// on an override, declared in a class that is not itself bound, whose original definition is a
/// member of a bound class. Overrides of members the bound class inherits from elsewhere
/// (<c>object.ToString</c>, Objective-C <c>NSObject</c> members) are not reported, nor are
/// overrides of a struct or enum projection's members (<c>Swift.Runtime.ISwiftStruct</c>), which
/// Swift never dispatches through, or implementations of abstract members.
/// </para>
/// <para>
/// Some overrides Swift does reach: the generator dispatches Swift's calls of an <c>open</c>
/// member back to a C# override when the member's shape allows it, and lists those members in a
/// <c>Swift.Runtime.SwiftDispatchedOverridesAttribute</c> on the bound class, each qualified by the
/// class that declares it, along with the constructors that allocate an instance able to dispatch
/// them. An override of a listed declaration (directly or through other overrides), declared in a
/// class whose nearest bound base class lists it, is not reported when every
/// constructor of the class reaches a listed constructor of that base. When the class derives from
/// the bound class through another C# class, every accessible constructor of the bound class must
/// be listed.
/// </para>
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class SwiftOverrideNotDispatchedAnalyzer : DiagnosticAnalyzer
{
    /// <summary>
    /// Diagnostic ID for a C# override of a member bound from Swift.
    /// </summary>
    public const string DiagnosticId = "SB1004";

    private static readonly LocalizableString Title =
        "Swift does not call C# overrides of members bound from Swift";

    private static readonly LocalizableString MessageFormat =
        "'{0}' overrides '{1}', which is bound from Swift. Swift code never calls this override: " +
        "it runs only when C# calls it, and calls Swift makes still run Swift's implementation.";

    private static readonly LocalizableString Description =
        "A C# subclass of a class bound from Swift is not a Swift subclass. Swift dispatches its own " +
        "calls through the Swift class hierarchy, so overriding a bound member, for example an open " +
        "hook the Swift library calls, does not change what the library does. Call the Swift API that " +
        "configures the behaviour instead, or suppress this warning when the override is meant only " +
        "for C# callers.";

    private const string Category = "Usage";

    private static readonly DiagnosticDescriptor Rule = new(
        DiagnosticId,
        Title,
        MessageFormat,
        Category,
        DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: Description);

    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
        ImmutableArray.Create(Rule);

    /// <inheritdoc/>
    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterSymbolStartAction(AnalyzeType, SymbolKind.NamedType);
    }

    /// <summary>
    /// Reports the overrides of a consumer class at the end of its analysis, once the base
    /// constructors its own constructors call are known.
    /// </summary>
    private static void AnalyzeType(SymbolStartAnalysisContext context)
    {
        var type = (INamedTypeSymbol)context.Symbol;
        if (type.TypeKind != TypeKind.Class || NamesSwiftObject(type))
            return;
        var bound = type.BaseType;
        while (bound is not null && !NamesSwiftObject(bound.OriginalDefinition))
            bound = bound.BaseType;
        if (bound is null)
            return;

        var listed = ListedMembers(bound);
        var directChild = listed.Count > 0 && SymbolEqualityComparer.Default.Equals(type.BaseType, bound);
        var baseCalls = new ConcurrentBag<(IMethodSymbol Constructor, IMethodSymbol Target)>();
        if (directChild)
        {
            // The base (or sibling) constructor each of this class's constructors chains to.
            context.RegisterOperationAction(operationContext =>
            {
                var invocation = (IInvocationOperation)operationContext.Operation;
                if (invocation.TargetMethod.MethodKind == MethodKind.Constructor
                    && operationContext.ContainingSymbol is IMethodSymbol { MethodKind: MethodKind.Constructor } constructor
                    && SymbolEqualityComparer.Default.Equals(constructor.ContainingType, type)
                    && invocation.Instance is IInstanceReferenceOperation)
                {
                    baseCalls.Add((constructor, invocation.TargetMethod));
                }
            }, OperationKind.Invocation);
        }

        context.RegisterSymbolEndAction(endContext =>
        {
            var allocatesBridge = directChild
                ? ConstructorsReachListed(type, bound, listed, baseCalls)
                : listed.Count > 0 && AccessibleConstructors(bound).All(c => listed.Contains(ConstructorName(c)));
            foreach (var member in type.GetMembers())
                AnalyzeMember(endContext, member, listed, allocatesBridge);
        });
    }

    private static void AnalyzeMember(SymbolAnalysisContext context, ISymbol member, HashSet<string> listed, bool allocatesBridge)
    {
        if (member is not (IMethodSymbol or IPropertySymbol or IEventSymbol) || !member.IsOverride)
            return;
        // Property and event accessors are reported through their property or event.
        if (member is IMethodSymbol method && method.MethodKind != MethodKind.Ordinary)
            return;

        var root = OriginalDefinition(member);
        if (root?.ContainingType is not { } rootOwner || !NamesSwiftObject(rootOwner.OriginalDefinition))
            return;
        // Swift dispatches dynamically only through a class. A struct or enum projection's members
        // are never called back by Swift, so overriding one (Swift.Runtime's hand-written projections
        // do, internally) bypasses nothing. An abstract member has no Swift implementation at all.
        if (root.IsAbstract || ImplementsSwiftStruct(rootOwner.OriginalDefinition))
            return;
        // The bound class the consumer's class derives from dispatches Swift's calls of this member:
        // the generator lists the bound declaration its bridge dispatches to, which this override
        // overrides when it is on the override's chain. A declaration elsewhere with the same C# name
        // (one a bound subclass declares `new`) is a different slot.
        if (allocatesBridge && OverridesListedDeclaration(member, listed))
            return;

        foreach (var location in member.Locations)
        {
            if (!location.IsInSource)
                continue;
            context.ReportDiagnostic(Diagnostic.Create(
                Rule,
                location,
                member.ToDisplayString(SymbolDisplayFormat.CSharpShortErrorMessageFormat),
                root.ToDisplayString(SymbolDisplayFormat.CSharpShortErrorMessageFormat)));
            return;
        }
    }

    /// <summary>The member an override chain starts from: the declaration no override replaces.</summary>
    private static ISymbol? OriginalDefinition(ISymbol member)
    {
        ISymbol? current = member;
        for (int guard = 0; current is not null && current.IsOverride && guard < 64; guard++)
        {
            ISymbol? next = current switch
            {
                IMethodSymbol m => m.OverriddenMethod,
                IPropertySymbol p => p.OverriddenProperty,
                IEventSymbol e => e.OverriddenEvent,
                _ => null,
            };
            if (next is null)
                return null;
            current = next;
        }
        return current?.OriginalDefinition;
    }

    /// <summary>
    /// Whether a declaration <paramref name="member"/> overrides, directly or through other
    /// overrides, is one <paramref name="listed"/> names.
    /// </summary>
    private static bool OverridesListedDeclaration(ISymbol member, HashSet<string> listed)
    {
        ISymbol? current = member;
        for (int guard = 0; current is not null && guard < 64; guard++)
        {
            if (DispatchedName(current) is { } name && listed.Contains(name))
                return true;
            if (!current.IsOverride)
                return false;
            current = current switch
            {
                IMethodSymbol m => m.OverriddenMethod,
                IPropertySymbol p => p.OverriddenProperty,
                _ => null,
            };
        }
        return false;
    }

    /// <summary>
    /// The entries of the <c>Swift.Runtime.SwiftDispatchedOverridesAttribute</c> on
    /// <paramref name="bound"/>, the nearest bound base class: its constructor allocates the Swift
    /// instance, so its list is what Swift reaches for an instance of a class derived from it.
    /// </summary>
    private static HashSet<string> ListedMembers(INamedTypeSymbol bound)
    {
        var listed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var attribute in bound.OriginalDefinition.GetAttributes())
        {
            if (attribute.AttributeClass is not { Name: "SwiftDispatchedOverridesAttribute" } attributeClass
                || !IsRuntimeNamespace(attributeClass.ContainingNamespace))
                continue;
            foreach (var argument in attribute.ConstructorArguments)
            {
                if (argument.Kind != TypedConstantKind.Array)
                    continue;
                foreach (var value in argument.Values)
                {
                    if (value.Value is string entry)
                        listed.Add(entry);
                }
            }
        }
        return listed;
    }

    /// <summary>
    /// Whether every constructor of <paramref name="type"/>, a direct subclass of
    /// <paramref name="bound"/>, ends in a listed constructor of the bound class. A constructor
    /// that calls a sibling (<c>this(…)</c>) reaches the bound class through it; one with no
    /// initializer the analysis saw, and an implicit constructor, call the parameterless one.
    /// </summary>
    private static bool ConstructorsReachListed(
        INamedTypeSymbol type, INamedTypeSymbol bound, HashSet<string> listed,
        IEnumerable<(IMethodSymbol Constructor, IMethodSymbol Target)> baseCalls)
    {
        var chained = new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default);
        foreach (var (constructor, target) in baseCalls)
        {
            chained.Add(constructor);
            if (SymbolEqualityComparer.Default.Equals(target.ContainingType, bound)
                && !listed.Contains(ConstructorName(target)))
                return false;
        }
        if (type.InstanceConstructors.All(chained.Contains))
            return true;
        // An implicit base() call: C# picks a parameterless constructor over one whose arguments all
        // have defaults. Every constructor it could pick must allocate the bridge.
        var candidates = AccessibleConstructors(bound)
            .Where(c => c.Parameters.All(p => p.IsOptional || p.IsParams))
            .ToList();
        if (candidates.Any(c => c.Parameters.Length == 0))
            candidates = candidates.Where(c => c.Parameters.Length == 0).ToList();
        return candidates.Count > 0 && candidates.All(c => listed.Contains(ConstructorName(c)));
    }

    /// <summary>
    /// The constructors of <paramref name="bound"/> another assembly's class can chain to, less the
    /// one generated subclasses use (a <c>Swift.Runtime.SwiftInheritanceChain</c> parameter).
    /// </summary>
    private static IEnumerable<IMethodSymbol> AccessibleConstructors(INamedTypeSymbol bound) =>
        bound.InstanceConstructors.Where(c =>
            c.DeclaredAccessibility is Accessibility.Public or Accessibility.Protected or Accessibility.ProtectedOrInternal
            && !c.Parameters.Any(p => p.Type is INamedTypeSymbol { Name: "SwiftInheritanceChain" } chain
                && IsRuntimeNamespace(chain.ContainingNamespace)));

    /// <summary>A constructor as the attribute lists it, for example <c>.ctor(System.Int32)</c>.</summary>
    private static string ConstructorName(IMethodSymbol constructor) =>
        ".ctor(" + string.Join(",", constructor.Parameters.Select(p => ClrName(p.Type) ?? "?")) + ")";

    /// <summary>
    /// <paramref name="member"/> as the attribute lists it: the CLR name of the class declaring it,
    /// then a property by its name, a method by its name and the CLR names of its parameter types,
    /// for example <c>Lib.Host.Transform(System.Int32)</c>. Null for a shape Swift never dispatches.
    /// </summary>
    private static string? DispatchedName(ISymbol member)
    {
        if (ClrName(member.ContainingType.OriginalDefinition) is not { } owner)
            return null;
        switch (member)
        {
            case IPropertySymbol { IsIndexer: false } property:
                return owner + "." + property.Name;
            case IMethodSymbol method:
                var parameters = new string[method.Parameters.Length];
                for (int i = 0; i < parameters.Length; i++)
                {
                    var parameter = method.Parameters[i];
                    if (parameter.RefKind != RefKind.None || ClrName(parameter.Type) is not { } typeName)
                        return null;
                    parameters[i] = typeName;
                }
                return owner + "." + method.Name + "(" + string.Join(",", parameters) + ")";
            default:
                return null;
        }
    }

    /// <summary>
    /// The namespace-qualified CLR name of a non-generic named type, nested types joined by dots:
    /// <c>int</c> and <c>nint</c> are <c>System.Int32</c> and <c>System.IntPtr</c>. A nullable value
    /// type is its underlying type's name with <c>?</c>, <c>System.Int32?</c> for <c>int?</c>; a
    /// nullable reference type is the type itself.
    /// </summary>
    private static string? ClrName(ITypeSymbol type)
    {
        if (type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T, TypeArguments.Length: 1 } nullable)
            return ClrName(nullable.TypeArguments[0]) is { } underlying ? underlying + "?" : null;
        if (type is not INamedTypeSymbol { IsGenericType: false } named)
            return null;
        var name = named.Name;
        for (var containing = named.ContainingType; containing is not null; containing = containing.ContainingType)
            name = containing.Name + "." + name;
        var ns = named.ContainingNamespace;
        return ns is null || ns.IsGlobalNamespace ? name : ns.ToDisplayString() + "." + name;
    }

    /// <summary>Whether <paramref name="type"/> names <c>Swift.Runtime.ISwiftObject</c> in its own base list.</summary>
    private static bool NamesSwiftObject(INamedTypeSymbol type)
    {
        foreach (var iface in type.Interfaces)
        {
            if (IsRuntimeInterface(iface, "ISwiftObject"))
                return true;
        }
        return false;
    }

    /// <summary>Whether <paramref name="type"/> projects a Swift struct or enum (<c>Swift.Runtime.ISwiftStruct</c>).</summary>
    private static bool ImplementsSwiftStruct(INamedTypeSymbol type)
    {
        foreach (var iface in type.AllInterfaces)
        {
            if (IsRuntimeInterface(iface, "ISwiftStruct"))
                return true;
        }
        return false;
    }

    private static bool IsRuntimeInterface(INamedTypeSymbol iface, string name) =>
        iface.Name == name && IsRuntimeNamespace(iface.ContainingNamespace);

    private static bool IsRuntimeNamespace(INamespaceSymbol? ns) =>
        ns is { Name: "Runtime" }
        && ns.ContainingNamespace is { Name: "Swift" } root
        && root.ContainingNamespace is { IsGlobalNamespace: true };
}
