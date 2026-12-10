// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.
//
// The MAUI template's AppDelegate with one addition, for iOS and for Mac Catalyst alike: once MAUI
// has launched the app, run the probe (nuke binding-tests --maui-consumer).

using Foundation;
using UIKit;

namespace MauiConsumer;

[Register("AppDelegate")]
public class AppDelegate : MauiUIApplicationDelegate
{
    protected override MauiApp CreateMauiApp() => MauiProgram.CreateMauiApp();

    public override bool FinishedLaunching(UIApplication application, NSDictionary? launchOptions)
    {
        var launched = base.FinishedLaunching(application, launchOptions);
        MauiConsumerProbe.Run();
        return launched;
    }
}
