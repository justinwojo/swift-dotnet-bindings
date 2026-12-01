// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System.Globalization;
using System.Text;

namespace BindingsGeneration
{
    /// <summary>
    /// Places the proxy's SB0003 marker on the interface members it stands for.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A protocol-typed value Swift vends is a proxy, so a member the proxy can only implement with a
    /// throwing forward stub fails on every call through the interface. The proxy carries the
    /// <c>[Obsolete]</c> SB0003 marker, but consumers hold the interface and the compiler binds their
    /// calls to the interface member, so the marker warned nobody.
    /// </para>
    /// <para>
    /// Which members get a stub is decided while the proxy is emitted, after the interface body. The
    /// interface therefore writes a placeholder line where each member's attributes go, the proxy is
    /// rendered before the body is flushed, and <see cref="Settle"/> turns each placeholder into the
    /// proxy's attribute for that member, or removes it.
    /// </para>
    /// </remarks>
    internal sealed class InterfaceForwardStubMarkers
    {
        private const string Prefix = "// @@SB0003-FORWARD-STUB:";
        private const string Suffix = "@@";

        private readonly List<BaseDecl> _slots = new();

        public InterfaceForwardStubMarkers(BufferedSourceWriter writer)
        {
            Writer = writer;
        }

        /// <summary>The interface body writer the placeholders are written to.</summary>
        public BufferedSourceWriter Writer { get; }

        /// <summary>
        /// Writes the placeholder for <paramref name="member"/> when <paramref name="writer"/> is the
        /// interface body. A member that already carries an unconditional <c>[Obsolete]</c> gets none,
        /// since a second one would not compile and the first already warns every caller.
        /// </summary>
        public void WritePlaceholder(BufferedSourceWriter writer, BaseDecl member, bool carriesObsolete)
        {
            if (!ReferenceEquals(writer, Writer) || carriesObsolete)
                return;
            var slot = _slots.Count;
            _slots.Add(member);
            writer.WriteLine($"{Prefix}{slot.ToString(CultureInfo.InvariantCulture)}{Suffix}");
        }

        /// <summary>
        /// Replaces every placeholder with the SB0003 attribute of the member it names when
        /// <paramref name="stubMessages"/> holds one, and removes it otherwise. Returns how many members
        /// were marked.
        /// </summary>
        public int Settle(IReadOnlyDictionary<BaseDecl, string>? stubMessages)
        {
            if (_slots.Count == 0)
                return 0;
            var text = Writer.WrittenText;
            var newLine = Writer.NewLine;
            var placeholders = new List<(int LineStart, int LineEnd, string Indent, int Slot)>();
            var at = text.IndexOf(Prefix, StringComparison.Ordinal);
            while (at >= 0)
            {
                var lineStart = text.LastIndexOf('\n', at) + 1;
                // A placeholder is a line of its own. The prefix anywhere else is member text (a doc
                // comment quoting it, say), not ours to settle.
                if (text.AsSpan(lineStart, at - lineStart).Trim().Length != 0)
                {
                    at = text.IndexOf(Prefix, at + Prefix.Length, StringComparison.Ordinal);
                    continue;
                }
                var digitsStart = at + Prefix.Length;
                var suffixAt = text.IndexOf(Suffix, digitsStart, StringComparison.Ordinal);
                var lineEnd = text.IndexOf(newLine, at, StringComparison.Ordinal);
                if (suffixAt < 0 || lineEnd < 0 || suffixAt > lineEnd
                    || !int.TryParse(text.AsSpan(digitsStart, suffixAt - digitsStart), NumberStyles.None, CultureInfo.InvariantCulture, out var slot)
                    || slot >= _slots.Count)
                {
                    throw new InvalidOperationException($"Malformed SB0003 forward-stub placeholder at offset {at}.");
                }
                placeholders.Add((lineStart, lineEnd + newLine.Length, text[lineStart..at], slot));
                at = text.IndexOf(Prefix, lineEnd, StringComparison.Ordinal);
            }

            var marked = 0;
            // Last to first, so each edit leaves the offsets of the ones before it valid.
            for (var i = placeholders.Count - 1; i >= 0; i--)
            {
                var (lineStart, lineEnd, indent, slot) = placeholders[i];
                var replacement = new StringBuilder();
                if (stubMessages != null && stubMessages.TryGetValue(_slots[slot], out var message))
                {
                    foreach (var line in ProtocolProxyEmitter.ForwardStubObsoleteLines(message))
                        replacement.Append(indent).Append(line).Append(newLine);
                    marked++;
                }
                Writer.ReplaceWritten(lineStart, lineEnd - lineStart, replacement.ToString());
            }
            return marked;
        }
    }
}
