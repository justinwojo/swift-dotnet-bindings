// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

namespace BindingsGeneration;

/// <summary>
/// One member <see cref="SimulatorOnlyMembers"/> marked: the library ships it only in its simulator
/// slice, so the binding refuses it on a device.
/// </summary>
public sealed record SimulatorOnlyMember(string Kind, string Declaration, string Symbol);

/// <summary>
/// Marks every member a library ships only in its simulator slice (<c>#if targetEnvironment(simulator)</c>).
///
/// <para>The binding is generated from the simulator slice, and one managed assembly serves the simulator
/// and the device. The device wrapper cannot export such a member (the wrapper compile guards its
/// <c>@_cdecl</c> with <c>#if targetEnvironment(simulator)</c> and drops its thunk from the device slice),
/// so on a device the C# member would reach a missing entry point. This pass flags the member's methods
/// and accessors with <see cref="MethodDecl.IsSimulatorOnly"/>, which makes the generated body throw
/// <see cref="System.PlatformNotSupportedException"/> off the simulator before any native call, and adds a
/// remark to the member's documentation. The managed surface stays the same on both slices.</para>
///
/// <para>The members are read from <see cref="SimulatorOnlyResult.Symbols"/>: the symbols of the members
/// the simulator ABI declares and the device ABI does not.</para>
/// </summary>
public static class SimulatorOnlyMembers
{
    /// <summary>The documentation remark on every simulator-only member.</summary>
    internal const string Remark =
        "Available only on the simulator: the library does not ship this member on devices, where calling it " +
        "throws PlatformNotSupportedException.";

    internal static IReadOnlyList<SimulatorOnlyMember> Apply(ModuleDecl module, IReadOnlySet<string> symbols)
    {
        ArgumentNullException.ThrowIfNull(module);
        ArgumentNullException.ThrowIfNull(symbols);
        var marked = new List<SimulatorOnlyMember>();
        if (symbols.Count == 0)
            return marked;

        var pass = new Pass(symbols, marked);
        foreach (var type in module.Types)
            pass.Type(type);
        foreach (var protocol in module.Protocols)
            pass.Type(protocol);
        foreach (var method in module.Methods)
            pass.Method(method);
        foreach (var property in module.Properties)
            pass.Property(property);
        return marked;
    }

    private sealed class Pass(IReadOnlySet<string> symbols, List<SimulatorOnlyMember> marked)
    {
        private readonly HashSet<BaseDecl> _visited = new(ReferenceEqualityComparer.Instance);

        public void Type(TypeDecl type)
        {
            if (!_visited.Add(type))
                return;
            foreach (var method in type.Methods)
                Method(method);
            foreach (var property in type.Properties)
                Property(property);
            foreach (var subscript in type.Subscripts)
                Subscript(subscript);
            foreach (var nested in type.Types)
                Type(nested);
        }

        public void Method(MethodDecl method)
        {
            if (!_visited.Add(method) || !Matches(method.MangledName, out var symbol))
                return;
            method.IsSimulatorOnly = true;
            AddRemark(method);
            marked.Add(new SimulatorOnlyMember(method.IsConstructor ? "initializer" : "method", Describe(method), symbol));
        }

        public void Property(PropertyDecl property)
        {
            if (!_visited.Add(property))
                return;
            MarkAccessors(property, property.Accessors, "property");
        }

        public void Subscript(SubscriptDecl subscript)
        {
            if (!_visited.Add(subscript))
                return;
            MarkAccessors(subscript, subscript.Accessors, "subscript");
        }

        /// <summary>
        /// A storage declaration is simulator-only when any of its accessors is, and then all of them
        /// are: the device ABI lacks the whole declaration, not one accessor.
        /// </summary>
        private void MarkAccessors(BaseDecl storage, IReadOnlyList<AccessorDecl> accessors, string kind)
        {
            string? symbol = null;
            foreach (var accessor in accessors)
            {
                if (Matches(accessor.Method.MangledName, out var found))
                {
                    symbol = found;
                    break;
                }
            }
            if (symbol is null)
                return;
            foreach (var accessor in accessors)
                accessor.Method.IsSimulatorOnly = true;
            AddRemark(storage);
            marked.Add(new SimulatorOnlyMember(kind, Describe(storage), symbol));
        }

        private bool Matches(string? mangledName, out string symbol)
        {
            symbol = mangledName ?? "";
            return !string.IsNullOrEmpty(mangledName) && symbols.Contains(mangledName);
        }

        private static void AddRemark(BaseDecl decl)
        {
            var doc = decl.Documentation ?? new DocComment();
            if (doc.Remarks.Contains(Remark))
                return;
            decl.Documentation = doc with { Remarks = new List<string>(doc.Remarks) { Remark } };
        }

        private static string Describe(BaseDecl decl) =>
            decl.ParentDecl is TypeDecl type ? $"{type.SwiftTypeName?.ToString() ?? type.Name}.{decl.Name}" : decl.Name;
    }
}
