// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

namespace BindingsGeneration;

/// <summary>
/// Documents a generic member whose same-named generic Swift overload C# could not declare beside it.
/// <para>
/// Swift can declare <c>decode&lt;T: Cell&gt;(_: T.Type = T.self, atIndex:)</c> beside
/// <c>decode&lt;T: Cell &amp; FastDecodable&gt;(_: T.Type = T.self, atIndex:)</c> and pick the more
/// constrained one for every type that satisfies it. In C# both project to
/// <c>Decode&lt;T&gt;(nint)</c>, so the type body emits the first and refuses the second as a
/// signature collision; the refused overload is still reachable through its concrete specializations
/// (<c>DecodeTestLibFlag</c>). A C# call <c>Decode&lt;Flag&gt;(…)</c> then runs the emitted
/// declaration's generic Swift implementation, not the overload Swift would have chosen for
/// <c>Flag</c>, and nothing at the call site says so. The emitted member's documentation names the
/// specializations instead.
/// </para>
/// <para>
/// The specializations are emitted after the type's members, so the remark is written into the
/// member's documentation once they exist, located through the member's recorded fragment. A
/// member whose fragment is gone (rolled back), whose refused twin bound no specialization, or
/// whose declaration line cannot be found is left as it is.
/// </para>
/// </summary>
internal static class GenericCollisionRemarks
{
    /// <summary>
    /// Records that the type body refused <paramref name="refused"/> because <paramref name="holder"/>,
    /// an emitted same-named generic sibling, already holds its C# signature.
    /// </summary>
    internal static void RecordRefusal(ModuleEmissionContext? context, MethodDecl holder, MethodDecl refused)
    {
        if (context is null || holder.ParentDecl is not TypeDecl parent)
            return;
        context.RecordGenericCollisionRefusal(parent, holder, refused);
    }

    /// <summary>
    /// Writes the remark into each recorded holder of <paramref name="parent"/> whose refused twin
    /// bound at least one concrete specialization under a name other than the holder's. Called once
    /// the parent's specializations are emitted.
    /// </summary>
    internal static void Apply(CSharpWriter csWriter, TypeDecl parent, ModuleEmissionContext? context)
    {
        if (context is null)
            return;
        var refusals = context.TakeGenericCollisionRefusals(parent);
        if (refusals.Count == 0)
            return;

        foreach (var holder in refusals.Select(r => r.Holder).Distinct(ReferenceEqualityComparer.Instance).Cast<MethodDecl>())
        {
            if (holder.EmittedCSharpName is not { Length: > 0 } csharpName)
                continue;
            // A specialization declared under the holder's own name is a C# overload of it, which a
            // call with that concrete argument type already resolves to; only one that had to take
            // another name (its parameters, with the metatype elided, are the holder's) is out of reach.
            var twins = refusals
                .Where(r => ReferenceEquals(r.Holder, holder))
                .Select(r => (Refused: r.Refused, Specializations: (IReadOnlyList<string>)context.EmittedSpecializationNames(r.Refused)
                    .Where(n => !string.Equals(n, csharpName, StringComparison.Ordinal)).ToList()))
                .Where(t => t.Specializations.Count > 0)
                .ToList();
            if (twins.Count == 0)
                continue;
            TryInsert(csWriter, holder, csharpName, BuildRemark(twins));
        }
    }

    /// <summary>The remark's lines, without indentation or the <c>///</c> prefix.</summary>
    internal static IReadOnlyList<string> BuildRemark(
        IReadOnlyList<(MethodDecl Refused, IReadOnlyList<string> Specializations)> twins)
    {
        var lines = new List<string> { "<remarks>" };
        foreach (var (refused, specializations) in twins)
        {
            var names = string.Join(", ", specializations.Distinct(StringComparer.Ordinal)
                .Select(n => $"<c>{XmlDocCommentEmitter.XmlEscape(n)}</c>"));
            lines.Add(
                $"Swift also declares <c>{XmlDocCommentEmitter.XmlEscape(SwiftSelector(refused))}</c> with other generic " +
                "constraints. C# cannot declare it beside this method, so it is bound only through its concrete " +
                $"specializations: {names}.");
        }
        lines.Add(
            "A call of this method with a concrete type argument runs this declaration's generic Swift " +
            "implementation, even for a type Swift itself would send to that overload; call the specialization " +
            "to run the overload Swift would choose.");
        lines.Add("</remarks>");
        return lines;
    }

    private static string SwiftSelector(MethodDecl method)
    {
        var labels = string.Concat(method.CSSignature.Skip(1).Select(arg =>
        {
            if (string.IsNullOrEmpty(arg.Name) || arg.Name == "_" || SwiftBuilder.IsAutoGeneratedArgName(arg.Name))
                return "_:";
            var label = NameProvider.RecoverSwiftArgumentLabel(arg);
            return (string.IsNullOrEmpty(label) ? "_" : label) + ":";
        }));
        return $"{method.GetSwiftName()}({labels})";
    }

    /// <summary>
    /// Inserts <paramref name="remark"/> at the end of the documentation block above the holder's
    /// declaration line, ahead of any attribute lines. Returns false when the holder's fragment or
    /// declaration line is not in the written text.
    /// </summary>
    internal static bool TryInsert(CSharpWriter csWriter, MethodDecl holder, string csharpName, IReadOnlyList<string> remark)
    {
        var text = csWriter.WrittenText;
        var owner = FragmentOwners.ForDecl(holder);
        var scope = csWriter.Fragments.BuildScopes(text.Length)
            .Where(s => s.Owner.Equals(owner) && s.End > s.Start)
            .OrderBy(s => s.Depth)
            .Cast<FragmentRecorder.RecordedScope?>()
            .FirstOrDefault();
        if (scope is not { } found)
            return false;

        var lines = SplitLines(text, found.Start, found.End);
        // The declaration: a non-comment line naming the member, `Name<` for a generic method.
        var declaration = lines.FindIndex(l =>
        {
            var trimmed = text.AsSpan(l.Start, l.End - l.Start).TrimStart();
            return !trimmed.StartsWith("//") && !trimmed.StartsWith("[")
                && trimmed.IndexOf($" {csharpName}<", StringComparison.Ordinal) >= 0;
        });
        if (declaration < 0)
            return false;

        // Walk up over the attribute lines, then the documentation lines; the remark closes the
        // documentation block (or opens one when the member has none) and stays ahead of attributes.
        var at = declaration;
        while (at > 0 && IsLineStarting(text, lines[at - 1], "["))
            at--;
        var insertAt = lines[at].Start;

        var (lineStart, lineEnd) = lines[declaration];
        var indentLength = 0;
        while (lineStart + indentLength < lineEnd && text[lineStart + indentLength] is ' ' or '\t')
            indentLength++;
        var indent = text.Substring(lineStart, indentLength);
        var inserted = string.Concat(remark.Select(line => $"{indent}/// {line}{csWriter.NewLine}"));
        csWriter.ReplaceWritten(insertAt, 0, inserted);
        return true;
    }

    private static bool IsLineStarting(string text, (int Start, int End) line, string prefix)
        => text.AsSpan(line.Start, line.End - line.Start).TrimStart().StartsWith(prefix, StringComparison.Ordinal);

    private static List<(int Start, int End)> SplitLines(string text, int start, int end)
    {
        var lines = new List<(int, int)>();
        var cursor = start;
        while (cursor < end)
        {
            var newline = text.IndexOf('\n', cursor, end - cursor);
            var lineEnd = newline < 0 ? end : newline;
            lines.Add((cursor, lineEnd));
            cursor = lineEnd + 1;
        }
        return lines;
    }
}
