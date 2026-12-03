// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

namespace BindingsGeneration;

/// <summary>
/// Whether a class member can be overridden, as Swift decides it and as the C# projection shows it.
/// <para>
/// Swift lets code outside a class's module override a member only when the member is <c>open</c>,
/// its class is <c>open</c>, the member is not <c>final</c>, and it is not declared in an extension
/// (an extension member is statically dispatched; only an <c>@objc</c> one can be overridden at all,
/// through the Objective-C runtime). A <c>public</c> member, or any member of a <c>public</c> class,
/// cannot be overridden outside the module. The parser reads <c>IsOpen</c> from the ABI descriptor's
/// <c>isOpen</c> on each declaration and accessor, confirmed by the interface's <c>open</c> modifier
/// (<see cref="SwiftInterfaceFacts.OpenDeclarations"/>): a descriptor from some builds marks plain
/// <c>public</c> members <c>isOpen</c> as well, so with no interface read a Swift declaration is not open.
/// </para>
/// <para>
/// <see cref="IsSwiftOverridable(MethodDecl)"/> and its overloads are the single reading of that rule.
/// <see cref="ProjectsVirtualSlot(MethodDecl)"/> is what the C# emitters call: a projected member is
/// <c>virtual</c> when Swift lets an outside subclass override it,
/// or when a subclass in the same module overrides it, which Swift allows for a <c>public</c> member
/// and whose C# projection needs the base slot for its <c>override</c>.
/// </para>
/// </summary>
public static class SwiftOverridability
{
    /// <summary>
    /// Whether code outside the defining module may override <paramref name="method"/> in Swift: an
    /// <c>open</c>, non-<c>final</c> member of an <c>open</c> class, not declared in an extension. An
    /// initializer is never overridable in this sense (<see cref="MethodDecl.InitializerKind"/> carries
    /// its kind). An accessor answers for itself, so an accessor narrower than its property reads apart
    /// from it. A <c>class func</c> that is <c>open</c> answers true; a <c>static func</c> is final.
    /// </summary>
    public static bool IsSwiftOverridable(MethodDecl method)
    {
        if (method.IsConstructor || method.IsFinal || !method.IsOpen || method.IsExtensionMethod)
            return false;
        return IsOpenClass(method.ParentDecl);
    }

    /// <summary>
    /// Whether code outside the defining module may override <paramref name="property"/> in Swift:
    /// an <c>open</c>, non-<c>final</c> property of an <c>open</c> class, not declared in an extension.
    /// </summary>
    public static bool IsSwiftOverridable(PropertyDecl property)
    {
        if (property.IsFinal || !property.IsOpen || property.IsFromExtension)
            return false;
        return IsOpenClass(property.ParentDecl);
    }

    /// <summary>
    /// Whether code outside the defining module may override <paramref name="subscript"/> in Swift:
    /// an <c>open</c>, non-<c>final</c> subscript of an <c>open</c> class, not declared in an extension.
    /// </summary>
    public static bool IsSwiftOverridable(SubscriptDecl subscript)
    {
        if (subscript.IsFinal || !subscript.IsOpen || subscript.IsFromExtension)
            return false;
        return IsOpenClass(subscript.ParentDecl);
    }

    /// <summary>
    /// Whether the C# projection of the class instance method <paramref name="method"/>, where it
    /// introduces the member, is <c>virtual</c>. True when Swift lets an outside subclass override it
    /// (<see cref="IsSwiftOverridable(MethodDecl)"/>) or a subclass of the same module overrides it
    /// (<see cref="MethodDecl.IsOverriddenInModule"/>). An <c>override</c> of a projected ancestor
    /// keeps the slot it inherits, sealed only where Swift says <c>final</c> (of the member or its class).
    /// </summary>
    public static bool ProjectsVirtualSlot(MethodDecl method)
    {
        if (IsSwiftOverridable(method))
            return true;
        return method.IsOverriddenInModule && !method.IsFinal
            && method.ParentDecl is ClassDecl { IsFinal: false };
    }

    /// <summary>
    /// Whether the C# projection of the class instance property <paramref name="property"/> carries an
    /// overridable slot. See <see cref="ProjectsVirtualSlot(MethodDecl)"/>.
    /// </summary>
    public static bool ProjectsVirtualSlot(PropertyDecl property)
    {
        if (IsSwiftOverridable(property))
            return true;
        return property.IsOverriddenInModule && !property.IsFinal
            && property.ParentDecl is ClassDecl { IsFinal: false };
    }

    /// <summary>
    /// Marks every instance method and property of <paramref name="classes"/> that a subclass among
    /// them overrides (<see cref="MethodDecl.IsOverriddenInModule"/>,
    /// <see cref="PropertyDecl.IsOverriddenInModule"/>), after their superclasses are linked. A method
    /// matches the overriding one as Swift binds an override (<see cref="IsOverriddenBy"/>: selector
    /// and return type), a property by Swift name: the Swift identity the
    /// emitter's override resolution requires of the member a C# <c>override</c> binds to. Every
    /// matching ancestor along the chain is marked, not only the nearest: the emitter binds an
    /// <c>override</c> to the nearest ancestor member it emitted, which can be a farther one when a
    /// nearer one was withheld.
    /// <para>
    /// The marks are a superset of the slots an emitted <c>override</c> uses. The emitter also needs
    /// the C# member that name lookup finds to be that Swift member: where a nearer class declares a
    /// different Swift member under the same C# name, the subclass's member hides it (<c>new</c>) and
    /// the marked slot goes unused. Neither direction can break the build or dispatch: an
    /// <c>override</c> is emitted only against a member with a slot, and a call through any of the C#
    /// members reaches the Swift member its receiver type names, which Swift dispatches itself.
    /// </para>
    /// Recomputes from scratch, so calling it again after relinking leaves no stale mark. Expects an
    /// acyclic hierarchy, as <c>ModuleProcessor.LinkSameModuleSuperclasses</c> leaves it.
    /// </summary>
    public static void MarkSameModuleOverrides(IEnumerable<ClassDecl> classes)
    {
        var all = classes.ToList();
        foreach (var classDecl in all)
        {
            foreach (var method in classDecl.Methods)
                method.IsOverriddenInModule = false;
            foreach (var property in classDecl.Properties)
                property.IsOverriddenInModule = false;
        }

        foreach (var classDecl in all)
        {
            if (classDecl.ResolvedSuperclass is null)
                continue;
            foreach (var method in classDecl.Methods)
            {
                if (!IsInstanceMember(method) || !method.IsOverride)
                    continue;
                for (var ancestor = classDecl.ResolvedSuperclass; ancestor != null; ancestor = ancestor.ResolvedSuperclass)
                {
                    foreach (var candidate in ancestor.Methods)
                    {
                        if (IsInstanceMember(candidate) && IsOverriddenBy(candidate, method, classDecl))
                            candidate.IsOverriddenInModule = true;
                    }
                }
            }
            foreach (var property in classDecl.Properties)
            {
                if (property.IsStatic || !property.IsOverride)
                    continue;
                for (var ancestor = classDecl.ResolvedSuperclass; ancestor != null; ancestor = ancestor.ResolvedSuperclass)
                {
                    foreach (var candidate in ancestor.Properties)
                    {
                        if (!candidate.IsStatic && candidate.Name == property.Name)
                            candidate.IsOverriddenInModule = true;
                    }
                }
            }
        }
    }

    /// <summary>
    /// Whether <paramref name="a"/> and <paramref name="b"/> are the same Swift selector: the same base
    /// name, both declared <c>async</c> or neither (Swift overloads on it, and only an <c>async</c>
    /// member overrides an <c>async</c> one; an isolation hop the binding projects as async is not
    /// part of the declaration), the same kind (instance or type member), and at every parameter
    /// position the same external argument label, parameter type and <c>inout</c>.
    /// A Swift <c>override</c> repeats its member's full name, so this is the identity an override
    /// shares with the member it overrides. The base name and types alone are not: two overloads
    /// that differ only by label (<c>process(first:)</c>, <c>process(second:)</c>) agree on both.
    /// </summary>
    public static bool IsSameSwiftSelector(MethodDecl a, MethodDecl b)
    {
        if (a.Name != b.Name || IsDeclaredAsync(a) != IsDeclaredAsync(b) || a.MethodType != b.MethodType
            || a.CSSignature.Count != b.CSSignature.Count)
            return false;
        // CSSignature[0] is the return type; parameters start at [1].
        for (var i = 1; i < a.CSSignature.Count; i++)
        {
            var left = a.CSSignature[i];
            var right = b.CSSignature[i];
            if (left.SwiftTypeSpec.ToString() != right.SwiftTypeSpec.ToString()
                || left.GetSwiftName() != right.GetSwiftName()
                || left.IsInOut != right.IsInOut)
                return false;
        }
        return true;
    }

    /// <summary>
    /// Whether <paramref name="candidate"/>, a member of an ancestor of <paramref name="overridingClass"/>,
    /// is a member that <paramref name="overriding"/> overrides in Swift. Both must be the same
    /// selector (<see cref="IsSameSwiftSelector"/>). Swift also overloads on the return type, so the
    /// return type decides among the ancestors' members of the selector:
    /// <list type="bullet">
    /// <item>A member with the overriding member's return type is overridden.</item>
    /// <item>Where ancestors declare members with that return type, those are what the override
    /// overrides directly; a member of another return type is overridden only through one of them
    /// that overrides it (an intermediate covariant override).</item>
    /// <item>Where none does, the override narrows the return type (a covariant override) of the
    /// selector's one return type along the chain. Two return types there leave it ambiguous without
    /// subtype facts, and neither is claimed: the override is then emitted as a new member, which
    /// compiles and still dispatches through Swift.</item>
    /// </list>
    /// </summary>
    public static bool IsOverriddenBy(MethodDecl candidate, MethodDecl overriding, ClassDecl overridingClass)
    {
        if (!IsSameSwiftSelector(candidate, overriding))
            return false;
        if (HasSameReturnType(candidate, overriding))
            return true;
        var sameReturn = new List<(MethodDecl Method, ClassDecl Owner)>();
        var otherReturnTypes = new HashSet<string>(StringComparer.Ordinal);
        for (var ancestor = overridingClass.ResolvedSuperclass; ancestor != null; ancestor = ancestor.ResolvedSuperclass)
        {
            foreach (var member in ancestor.Methods)
            {
                if (!IsSameSwiftSelector(member, overriding))
                    continue;
                if (HasSameReturnType(member, overriding))
                    sameReturn.Add((member, ancestor));
                else
                    otherReturnTypes.Add(ReturnTypeKey(member));
            }
        }
        if (sameReturn.Count > 0)
            return sameReturn.Any(s => s.Method.IsOverride && IsOverriddenBy(candidate, s.Method, s.Owner));
        return otherReturnTypes.Count == 1;
    }

    private static bool IsDeclaredAsync(MethodDecl method) => method.IsAsync && !method.IsAsyncByIsolation;

    private static bool HasSameReturnType(MethodDecl a, MethodDecl b) => ReturnTypeKey(a) == ReturnTypeKey(b);

    private static string ReturnTypeKey(MethodDecl method)
        => method.CSSignature.Count > 0 ? method.CSSignature[0].SwiftTypeSpec.ToString() : string.Empty;

    private static bool IsOpenClass(BaseDecl? parent) =>
        parent is ClassDecl { IsOpen: true, IsFinal: false, IsActor: false };

    private static bool IsInstanceMember(MethodDecl method) =>
        method.MethodType != MethodType.Static && !method.IsConstructor && !method.IsAccessor;
}
