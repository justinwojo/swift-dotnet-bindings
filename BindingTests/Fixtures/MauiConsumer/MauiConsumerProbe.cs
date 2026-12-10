// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.
//
// The probe nuke binding-tests --maui-consumer adds to the MAUI template app. It calls Swift through
// the packed CaseOrder binding once the MAUI app object exists and prints each value it got back; the
// build judges the values (build/Models/MauiConsumerVerdict.cs), so the app holds no expectation.

#if IOS || MACCATALYST
namespace MauiConsumer;

internal static class MauiConsumerProbe
{
#if DEBUG
    private const string Configuration = "Debug";
#else
    private const string Configuration = "Release";
#endif

    public static void Run()
    {
        Print($"START config={Configuration}");
        var checks = 0;
        var threw = 0;

        void Check(string name, Func<string> read)
        {
            checks++;
            string value;
            try
            {
                value = read();
            }
            catch (Exception e)
            {
                threw++;
                value = $"THREW {e.GetType().Name}: {e.Message.ReplaceLineEndings(" ")}";
            }
            Print($"CHECK {name} {value}");
        }

        // The MAUI application object, so the run shows the MAUI app came up and not only its process.
        Check("maui-app", () => Application.Current?.GetType().FullName ?? "(none)");

        var palette = new Lazy<global::CaseOrder.Palette>(() => new global::CaseOrder.Palette());
        Check("raw-value-enum", () => palette.Value.Name(global::CaseOrder.Shade.Late));
        Check("enum-result", () => palette.Value.GetLate().Tag.ToString());
        Check("payload", () => palette.Value.Solid(7).TryGetSolid(out var payload) ? payload.ToString() : "(no payload)");
        Check("payload-argument", () => palette.Value.Describe(palette.Value.Solid(7)));
        Check("plain-enum", () => palette.Value.MoodName(global::CaseOrder.Mood.Calm));
        Check("nested-class", () => new global::CaseOrder.Studio.Easel().Label);

        Print($"DONE checks={checks} threw={threw}");
        Console.WriteLine("RESULTS FLUSHED");
        Console.WriteLine(threw == 0 ? "TEST SUCCESS" : "TEST FAILURE");
        Console.Out.Flush();
    }

    private static void Print(string line) => Console.WriteLine("MAUICONSUMER " + line);
}
#endif
