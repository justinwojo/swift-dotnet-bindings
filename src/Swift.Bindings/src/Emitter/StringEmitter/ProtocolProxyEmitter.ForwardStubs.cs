// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

namespace BindingsGeneration;

/// <summary>
/// The members whose forward dispatch the proxy stubs. A call through the interface on a value
/// Swift vended lands on the proxy, so a member the proxy implements with a throwing body carries
/// the SB0003 <c>[Obsolete]</c> on the interface as well (<see cref="ProtocolHandler"/> copies it
/// there); on the proxy alone the warning reached nobody, since consumers hold the interface.
/// </summary>
public partial class ProtocolProxyEmitter
{
    private readonly Dictionary<BaseDecl, string> _forwardStubMessages = new(ReferenceEqualityComparer.Instance);

    /// <summary>
    /// The SB0003 message of every member the proxy implements with a throwing forward stub,
    /// keyed by the declaration it stands for (by reference).
    /// </summary>
    internal IReadOnlyDictionary<BaseDecl, string> ForwardStubMessages => _forwardStubMessages;

    private void WriteForwardStubObsolete(CSharpWriter writer, BaseDecl member, string message)
    {
        _forwardStubMessages.TryAdd(member, message);
        foreach (var line in ForwardStubObsoleteLines(message))
            writer.WriteLine(line);
    }

    /// <summary>The SB0003 attribute lines for <paramref name="message"/>, unindented.</summary>
    internal static IReadOnlyList<string> ForwardStubObsoleteLines(string message) =>
    [
        $"[Obsolete(\"{message}\",",
        "    DiagnosticId = \"SB0003\",",
        "    UrlFormat = \"https://github.com/justinwojo/swift-dotnet-bindings/wiki/Troubleshooting\")]",
    ];
}
