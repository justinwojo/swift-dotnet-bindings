// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System.Runtime.InteropServices;
using Foundation;
using Swift;
using Swift.Runtime;
using SbCrossInit;

// The consumer of nuke binding-tests --mono-crossinit: a second assembly that uses the binding's
// enum only as a type argument and a Type, never calling the binding's code, as another binding
// that returns it in an Optional, an array or a Result does. Each check prints one line and the
// binding's initializer prints its own when it runs, so the build reads both what each lookup found
// and which lookup ran the initializer. The build judges the lines; the app only reports them.
//
// The build launches the app once per registry, naming on the command line the check that runs
// first (--xinit-first <name>): a module initializer runs once per process, so only the first
// lookup of a launch meets the binding's registrations missing. The late-* checks then use enums of
// this app whose metadata is registered only after a first use failed, the shape of metadata that
// becomes available later in the process, and require the second use to succeed.
static class Program
{
    // The binding's lookups, each its own registry path. Run in this order, rotated to start at the
    // named one.
    static readonly (string Name, Func<string> Body)[] CrossChecks =
    [
        ("codec", () => SimpleEnumCaseCodecs.TryGet(typeof(CrossInitMode), out _) ? "found" : "MISSING"),
        ("conformance", () => ProtocolConformanceDescriptor.TryGet<CrossInitMode, ISwiftHashable>(out _) ? "found" : "MISSING"),
        ("optional", () => OptionalRoundTrip(CrossInitMode.Second)),
        ("array", () => ArrayRoundTrip(CrossInitMode.Third)),
        ("result", () => ResultRoundTrip<CrossInitMode>(CrossInitMode.First)),
    ];

    enum LateArrayKind : int { First = 0, Second = 1 }

    enum LateOptionalKind : int { First = 0, Second = 1 }

    enum LateResultKind : int { First = 0, Second = 1 }

    static int failures;

    static int Main()
    {
        Emit($"Runtime flavor: IsMonoRuntime={SwiftRuntimeInfo.IsMonoRuntime}, IsNativeAotRuntime={SwiftRuntimeInfo.IsNativeAotRuntime}, "
            + $"Framework={AppContext.TargetFrameworkName}, Runtime={RuntimeInformation.FrameworkDescription}");

        var arguments = NSProcessInfo.ProcessInfo.Arguments;
        var at = Array.IndexOf(arguments, "--xinit-first");
        var first = at >= 0 && at + 1 < arguments.Length ? arguments[at + 1] : "";
        var startAt = Array.FindIndex(CrossChecks, c => c.Name == first);

        // Naming the binding's assembly loads it without running its initializer, which is the state
        // another binding's code leaves it in.
        Emit($"XINIT START binding={typeof(CrossInitMode).Assembly.GetName().Name} first={first}");
        if (startAt >= 0)
        {
            for (var i = 0; i < CrossChecks.Length; i++)
            {
                var (name, body) = CrossChecks[(startAt + i) % CrossChecks.Length];
                Check(name, body);
            }
            Check("late-array", () => AfterLateRegistration<LateArrayKind>(() => ArrayRoundTrip(LateArrayKind.Second)));
            Check("late-optional", () => AfterLateRegistration<LateOptionalKind>(() => OptionalRoundTrip(LateOptionalKind.Second)));
            Check("late-result", () => AfterLateRegistration<LateResultKind>(() => ResultRoundTrip(LateResultKind.First)));
        }
        else
            failures++;

        Emit($"XINIT DONE failures={failures}");
        Emit("RESULTS FLUSHED");
        Emit(failures == 0 ? "TEST SUCCESS" : $"TEST FAILURE: {failures} check(s) failed");
        Environment.Exit(failures == 0 ? 0 : 1);
        return 0;
    }

    static string OptionalRoundTrip<T>(T value) where T : struct, Enum
    {
        using var optional = SwiftOptional<T>.NewSome(value);
        return optional.Some.Equals(value) ? "ok" : $"WRONG {optional.Some}";
    }

    static string ArrayRoundTrip<T>(T value) where T : struct, Enum
    {
        using var array = new SwiftArray<T>();
        array.Append(value);
        return array.Count == 1 && array[0].Equals(value) ? "ok" : $"WRONG count={array.Count} first={array[0]}";
    }

    // Zeroed memory is a Result<T, any Error> holding .success of T's first case: tag 0, payload 0,
    // nothing to retain. Reading it back needs the Result's metadata, which needs T's.
    static string ResultRoundTrip<T>(T expected) where T : struct, Enum
    {
        var source = Marshal.AllocHGlobal(64);
        Marshal.Copy(new byte[64], 0, source, 64);
        try
        {
            using var result = (SwiftResult<T, ExistentialContainer1>)
                SwiftObjectHelper<SwiftResult<T, ExistentialContainer1>>.NewFromPayload(source);
            return result.IsSuccess && result.Success.Equals(expected) ? "ok" : $"WRONG success={result.IsSuccess}";
        }
        finally
        {
            Marshal.FreeHGlobal(source);
        }
    }

    // The first use of T must fail on T's missing metadata (nothing registered it) without leaving
    // the container type unusable; once T's metadata is registered, the same use must succeed.
    static string AfterLateRegistration<T>(Func<string> use) where T : struct, Enum
    {
        try
        {
            var outcome = use();
            return $"WRONG first use reported '{outcome}' before {typeof(T).Name}'s metadata was registered";
        }
        catch (TypeInitializationException ex)
        {
            return $"WRONG first use threw TypeInitializationException: {ex.InnerException?.Message.Split('\n')[0]}";
        }
        catch (Exception ex)
        {
            // Expected: T's metadata is not registered yet. Anything else proves nothing about a
            // failed resolution being retried.
            var missing = $"Unable to get type metadata for type {typeof(T).Name}";
            var cause = ex;
            while (cause is not null && !(cause is SwiftRuntimeException && cause.Message.Contains(missing, StringComparison.Ordinal)))
                cause = cause.InnerException;
            if (cause is null)
                return $"WRONG first use threw {ex.GetType().Name}: {ex.Message.Split('\n')[0]}";
        }
        TypeMetadata.RegisterMetadata(typeof(T), TypeMetadata.GetTypeMetadataOrThrow<int>());
        return use();
    }

    static void Check(string name, Func<string> body)
    {
        string outcome;
        try { outcome = body(); }
        catch (Exception ex) { outcome = $"THREW {ex.GetType().Name}: {ex.Message.Split('\n')[0]}"; }
        if (outcome is not ("ok" or "found"))
            failures++;
        Emit($"XINIT CHECK {name} {outcome}");
    }

    static void Emit(string line)
    {
        Console.WriteLine(line);
        Console.Out.Flush();
    }
}
