// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using System.Collections.Generic;
using Xunit;

namespace BindingsGeneration.Tests
{
    /// <summary>
    /// Unit tests for <see cref="StructuralBraceScanner"/>, the shared lexer the brace-walking
    /// block finders rely on. The central guarantees: braces inside string/char literals and
    /// comments are NOT structural, block-comment nesting carries across lines, and on input with
    /// no braces inside strings/comments the scan is byte-for-byte identical to a raw <c>{</c>/<c>}</c>
    /// count (so the existing callers' behavior on clean generated source is preserved exactly).
    /// </summary>
    public class StructuralBraceScannerTests
    {
        [Fact]
        public void CleanLines_ReportExpectedStructuralDeltasAndOpenBraceFlags()
        {
            var cases = new[]
            {
                ("func f() {", 1, true),
                ("}", -1, false),
                ("{ }", 0, true),
                ("{ { }", 1, true),
                ("} }", -2, false),
                ("    return 0", 0, false),
            };
            foreach (var (line, expectedDelta, expectedSawOpen) in cases)
            {
                int depth = 0;
                bool sawOpen = false;
                var delta = StructuralBraceScanner.NetLineDelta(line, ref depth, ref sawOpen);
                Assert.True((delta, sawOpen, depth) == (expectedDelta, expectedSawOpen, 0),
                    $"Line '{line}': expected ({expectedDelta}, {expectedSawOpen}, 0), got ({delta}, {sawOpen}, {depth}).");
            }
        }

        [Fact]
        public void MixedLines_ReportOnlyStructuralBracesAndCarryNestedCommentDepth()
        {
            var cases = new (string Text, int[] Deltas, int CommentDepth)[]
            {
                ("""let suffix = "}" + "{" + "a\"}{" """, [], 0),
                ("let open = '{'; let close = '}';", [], 0),
                ("""func f(prefix: String = "}") { // }""", [1], 0),
                ("/* } { } */", [], 0),
                ("    if flag { /* } */", [1], 0),
                ("    /* begins { /* nested }", [], 2),
                ("       } */ } still in the outer comment", [], 1),
                ("       } still in the outer comment", [], 1),
                ("    */ } { } // {", [-1, 1, -1], 0),
                ("}", [-1], 0),
            };
            int scanDepth = 0;
            int netDepth = 0;
            bool sawOpen = false;
            bool expectedSawOpen = false;
            int balance = 0;

            foreach (var (line, expectedBraces, expectedDepth) in cases)
            {
                var braces = new List<int>();
                StructuralBraceScanner.ScanLine(line, ref scanDepth, braces.Add);
                Assert.True(expectedBraces.SequenceEqual(braces),
                    $"Line '{line}': expected braces [{string.Join(", ", expectedBraces)}], got [{string.Join(", ", braces)}].");
                int delta = StructuralBraceScanner.NetLineDelta(line, ref netDepth, ref sawOpen);
                Assert.True(delta == expectedBraces.Sum(),
                    $"Line '{line}': expected net delta {expectedBraces.Sum()}, got {delta}.");
                balance += delta;
                Assert.True(scanDepth == expectedDepth && netDepth == expectedDepth,
                    $"Line '{line}': expected comment depth {expectedDepth}, got {scanDepth} and {netDepth}.");
                expectedSawOpen |= expectedBraces.Contains(1);
                Assert.True(sawOpen == expectedSawOpen, $"Line '{line}': expected sawOpen = {expectedSawOpen}.");
            }

            Assert.Equal(0, balance);
        }

    }
}
