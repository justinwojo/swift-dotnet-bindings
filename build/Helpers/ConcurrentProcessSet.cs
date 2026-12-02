// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using Nuke.Common.Tooling;

/// <summary>
/// Owns the processes a step starts so they can run side by side, and stops every one of them when
/// the step fails. A step that overlaps independent processes still reports its verdicts in a fixed
/// order, so a failure it throws can arrive while siblings are still running; without this they
/// would outlive the build, keep writing into the directories a rerun is about to use, and hold
/// CPU the rerun needs.
/// </summary>
sealed class ConcurrentProcessSet
{
    readonly object gate = new();
    readonly List<IProcess> started = new();
    bool aborted;

    /// <summary>
    /// Starts a process with its output captured rather than logged, as every caller replays it on
    /// failure. Throws once <see cref="Abort"/> has run, so a sibling that finishes after the step
    /// failed cannot start the next process of its chain.
    /// </summary>
    /// <param name="onOutputLine">Sees each output line as it arrives (on the reader's thread, so it
    /// must not block); the output is still captured and not logged.</param>
    public IProcess Start(string toolPath, string arguments, string workingDirectory, Action<string>? onOutputLine = null)
    {
        lock (gate)
        {
            if (aborted)
                throw new OperationCanceledException("A sibling step failed; no further processes are started.");
            // Nuke hands output to a logger only when it logs output; this one only observes.
            var process = onOutputLine is null
                ? ProcessTasks.StartProcess(toolPath, arguments, workingDirectory: workingDirectory, logOutput: false)
                : ProcessTasks.StartProcess(toolPath, arguments, workingDirectory: workingDirectory, logOutput: true,
                    logger: (_, text) => onOutputLine(text));
            started.Add(process);
            return process;
        }
    }

    /// <summary>
    /// Refuses further starts, kills every started process that is still running (with its child
    /// processes: a generator drives swiftc and clang) and waits for each to exit.
    /// </summary>
    public void Abort()
    {
        IProcess[] snapshot;
        lock (gate)
        {
            aborted = true;
            snapshot = started.ToArray();
        }

        foreach (var process in snapshot)
        {
            try
            {
                if (!process.HasExited)
                    Process.GetProcessById(process.Id).Kill(entireProcessTree: true);
            }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or System.ComponentModel.Win32Exception)
            {
                // Exited between the check and the kill.
            }
        }

        foreach (var process in snapshot)
        {
            try { process.WaitForExit(); }
            catch (Exception ex) when (ex is InvalidOperationException) { }
        }
    }
}
