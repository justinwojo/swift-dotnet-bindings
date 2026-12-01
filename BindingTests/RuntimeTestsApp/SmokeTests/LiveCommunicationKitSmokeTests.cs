// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#if LIVECOMMUNICATIONKIT_SMOKE
using System;
using System.Runtime.Versioning;
using RuntimeTestsApp.Infrastructure;

namespace RuntimeTestsApp.SmokeTests;

/// <summary>
/// Smoke test for the Apple-framework direct-mode pipeline on LiveCommunicationKit.
/// Consumes the externally-built <c>LiveCommunicationKit.Swift.iOS.dll</c> +
/// <c>LiveCommunicationKitSwiftBindings.xcframework</c> from the gitignored in-tree
/// snapshot at <c>BindingTests/obj/LiveCommunicationKitSnapshot/</c> and exercises
/// metadata-only assertions.
///
/// Gated by <c>LIVECOMMUNICATIONKIT_SMOKE</c>. Regenerate with
/// <c>nuke regenerate-apple-snapshot --framework LiveCommunicationKit</c>.
///
/// <b>Note:</b> LiveCommunicationKit requires <c>SupportedOSPlatformVersion=26.0</c>
/// in the snapshot csproj. Test methods are annotated with
/// <c>[SupportedOSPlatform("ios26.0")]</c>.
///
/// <b>Deliberately excluded:</b> Anything requiring an active VoIP session or
/// CallKit integration. This smoke test is strictly metadata-only.
/// </summary>
public class LiveCommunicationKitSmokeTests : TestBase
{
    public LiveCommunicationKitSmokeTests(TestResults results) : base(results) { }

    [SupportedOSPlatform("ios26.0")]
    public void TestRepresentativeTypesLoad()
    {
        try
        {
            AssertEqual("LiveCommunicationKit.Conversation", typeof(LiveCommunicationKit.Conversation).FullName,
                "LiveCommunicationKit.Conversation resolves from the generated binding");
            AssertEqual("LiveCommunicationKit.StartConversationAction", typeof(LiveCommunicationKit.StartConversationAction).FullName,
                "LiveCommunicationKit.StartConversationAction resolves from the generated binding");
        }
        catch (Exception ex)
        {
            LogExceptionChain(ex);
            throw;
        }
    }

    private static void LogExceptionChain(Exception ex)
    {
        var inner = ex;
        var depth = 0;
        while (inner != null)
        {
            TestLogger.Info($"  [ex{depth}] {inner.GetType().FullName}: {inner.Message}");
            if (inner.StackTrace != null)
                TestLogger.Info($"  [ex{depth}] stack: {inner.StackTrace}");
            inner = inner.InnerException;
            depth++;
        }
    }
}

#endif
