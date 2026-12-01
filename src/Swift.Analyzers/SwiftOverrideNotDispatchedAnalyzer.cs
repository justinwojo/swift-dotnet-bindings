// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Swift.Analyzers;

/// <summary>
/// Roslyn analyzer that warns when consumer code overrides a member of a class bound from Swift.
/// <para>
/// A bound Swift class's instance members are <c>virtual</c> in C#, so a C# subclass can override
/// them, and C# callers reach the override. Swift code never does: the binding calls into Swift,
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
        context.RegisterSymbolAction(AnalyzeMember, SymbolKind.Method, SymbolKind.Property, SymbolKind.Event);
    }

    private static void AnalyzeMember(SymbolAnalysisContext context)
    {
        var member = context.Symbol;
        if (!member.IsOverride)
            return;
        // Property and event accessors are reported through their property or event.
        if (member is IMethodSymbol method && method.MethodKind != MethodKind.Ordinary)
            return;

        var owner = member.ContainingType;
        if (owner is null || owner.TypeKind != TypeKind.Class || NamesSwiftObject(owner))
            return;

        var root = OriginalDefinition(member);
        if (root?.ContainingType is not { } rootOwner || !NamesSwiftObject(rootOwner.OriginalDefinition))
            return;
        // Swift dispatches dynamically only through a class. A struct or enum projection's members
        // are never called back by Swift, so overriding one (Swift.Runtime's hand-written projections
        // do, internally) bypasses nothing. An abstract member has no Swift implementation at all.
        if (root.IsAbstract || ImplementsSwiftStruct(rootOwner.OriginalDefinition))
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
        iface.Name == name
        && iface.ContainingNamespace is { Name: "Runtime" } ns
        && ns.ContainingNamespace is { Name: "Swift" } root
        && root.ContainingNamespace is { IsGlobalNamespace: true };
}
