// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BindingsGeneration.Tests
{
    /// <summary>
    /// The wrapper is built in two steps, compile to objects then link, so that a relink reuses the
    /// objects and a compile of byte-identical inputs reuses an earlier compile's objects. These pin
    /// the command shape, when the compile step runs, and what the reuse key sees.
    /// </summary>
    public sealed class SwiftWrapperObjectCacheTests : IDisposable
    {
        private const string StrongFoundation = """
            Load command 15
                      cmd LC_LOAD_DYLIB
                  cmdsize 88
                     name /System/Library/Frameworks/Foundation.framework/Foundation (offset 24)
            """;

        private const string WeakFoundation = """
            Load command 15
                      cmd LC_LOAD_WEAK_DYLIB
                  cmdsize 88
                     name /System/Library/Frameworks/Foundation.framework/Foundation (offset 24)
            """;

        private readonly string _dir = Directory.CreateTempSubdirectory("wrapper-objects-").FullName;

        public void Dispose()
        {
            try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
        }

        private string Write(string relative, string text)
        {
            var path = Path.Combine(_dir, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text);
            return path;
        }

        [Fact]
        public void InvokeSwiftCompiler_CompilesOnce_ThenLinksTheObjects_AndARelinkOnlyLinks()
        {
            var source = Write("build/Wrapper.swift", "public func a() {}\n");
            var runner = new ObjectWritingRunner(StrongFoundation, WeakFoundation);
            var module = "TwoStep" + Guid.NewGuid().ToString("N");

            SwiftWrapperCompiler.InvokeSwiftCompiler(
                new List<string> { source }, Path.Combine(_dir, "out1/Binary"), module,
                "arm64-apple-ios15.0-simulator", "/sdk/iPhoneSimulator.sdk", Path.Combine(_dir, "fw"),
                runner, NullLogger.Instance, thunkObjectFiles: new[] { Path.Combine(_dir, "Thunks.o") });

            var compile = Assert.Single(runner.Compiles);
            Assert.StartsWith("swiftc -c -parse-as-library ", compile, StringComparison.Ordinal);
            Assert.Contains($"\"{source}\"", compile);
            Assert.Contains("-module-name " + module, compile);
            Assert.DoesNotContain("-Xlinker", compile);
            Assert.DoesNotContain(" -o ", compile);

            // The first link and the weak-link relink both link the compiled objects: no source, and
            // the wrapper's object ahead of the thunk object, where the source stood.
            Assert.Equal(2, runner.Links.Count);
            var objects = runner.WrittenObjects.ToList();
            Assert.Single(objects);
            foreach (var link in runner.Links)
            {
                Assert.DoesNotContain(".swift\"", link);
                Assert.EndsWith($"\"{objects[0]}\" \"{Path.Combine(_dir, "Thunks.o")}\"", link);
            }
            Assert.Contains("-Xlinker -weak_framework -Xlinker Foundation ", runner.Links[1]);
        }

        [Fact]
        public void InvokeSwiftCompiler_ReusesTheObjectsOfAByteIdenticalCompile_AndRecompilesAChangedSource()
        {
            var source = Write("build/Wrapper.swift", "public func a() {}\n");
            var shadow = Path.Combine(_dir, "build/precompiled");
            Write("build/precompiled/Lib.framework/Modules/Lib.swiftmodule/arm64.swiftmodule", "module-v1");
            var runner = new ObjectWritingRunner(WeakFoundation, WeakFoundation, WeakFoundation, WeakFoundation, WeakFoundation, WeakFoundation);
            var module = "Reuse" + Guid.NewGuid().ToString("N");

            void Compile(string output) => SwiftWrapperCompiler.InvokeSwiftCompiler(
                new List<string> { source }, Path.Combine(_dir, output, "Binary"), module,
                "arm64-apple-ios15.0-simulator", "/sdk/iPhoneSimulator.sdk", Path.Combine(_dir, "fw"),
                runner, NullLogger.Instance, precompiledShadowFrameworkPaths: new[] { shadow });

            Compile("out1");
            Compile("out2");
            Assert.Single(runner.Compiles);
            Assert.Equal(2, runner.Links.Count);
            Assert.Equal(runner.Links[0], runner.Links[1].Replace("out2", "out1", StringComparison.Ordinal));

            // A rewritten shadow module of the same length is a different input.
            Write("build/precompiled/Lib.framework/Modules/Lib.swiftmodule/arm64.swiftmodule", "module-v2");
            Compile("out3");
            Assert.Equal(2, runner.Compiles.Count);

            // So is a rewritten source.
            File.WriteAllText(source, "public func b() {}\n");
            Compile("out4");
            Assert.Equal(3, runner.Compiles.Count);
        }

        [Fact]
        public void InvokeSwiftCompiler_DoesNotRememberACompileThatFailed()
        {
            var source = Write("build/Wrapper.swift", "public func a() {}\n");
            var runner = new ObjectWritingRunner(WeakFoundation) { FailNextCompile = true };
            var module = "Failed" + Guid.NewGuid().ToString("N");

            void Compile() => SwiftWrapperCompiler.InvokeSwiftCompiler(
                new List<string> { source }, Path.Combine(_dir, "out/Binary"), module,
                "arm64-apple-ios15.0-simulator", "/sdk/iPhoneSimulator.sdk", Path.Combine(_dir, "fw"),
                runner, NullLogger.Instance);

            var ex = Assert.Throws<InvalidOperationException>(Compile);
            Assert.Contains("Wrapper.swift:1:1: error: boom", ex.Message);
            Assert.Empty(runner.Links);

            Compile();
            Assert.Equal(2, runner.Compiles.Count);
            Assert.Single(runner.Links);
        }

        [Fact]
        public void Key_FollowsTheBytesOfTheSourcesAndOfEverySearchPath()
        {
            var source = Write("build/Wrapper.swift", "public func a() {}\n");
            var shadowFile = Write("build/precompiled/Lib.swiftmodule", "aaaa");
            var depFile = Write("deps/Dep.framework/Dep", "bbbb");
            var shadow = Path.GetDirectoryName(shadowFile)!;
            var deps = Path.Combine(_dir, "deps");
            string? Key(string command = "swiftc -c") =>
                SwiftWrapperObjectCache.Key(command, new[] { source }, new[] { shadow, deps });

            var original = Key();
            Assert.NotNull(original);
            Assert.Equal(original, Key());
            Assert.NotEqual(original, Key("swiftc -c -DX"));

            // A same-length rewrite that keeps the modification time, in either search path.
            var shadowChanged = RewriteKeepingTime(shadowFile, "aaab");
            Assert.NotEqual(original, shadowChanged);
            var depChanged = RewriteKeepingTime(depFile, "bbbc");
            Assert.NotEqual(shadowChanged, depChanged);

            File.WriteAllText(source, "public func b() {}\n");
            Assert.NotEqual(depChanged, Key());

            File.Delete(source);
            Assert.Null(Key());

            string? RewriteKeepingTime(string path, string text)
            {
                var time = File.GetLastWriteTimeUtc(path);
                File.WriteAllText(path, text);
                File.SetLastWriteTimeUtc(path, time);
                return Key();
            }
        }

        [Fact]
        public void Key_FollowsSymbolicLinks_ToTheirTargetsAndTheirBytes()
        {
            var first = Write("builds/one/Dep.framework/Dep", "bbbb");
            Write("builds/two/Dep.framework/Dep", "cccc");
            var deps = Path.Combine(_dir, "deps");
            Directory.CreateDirectory(deps);
            var link = Path.Combine(deps, "Dep.framework");
            Directory.CreateSymbolicLink(link, Path.GetDirectoryName(first)!);
            var source = Write("build/Wrapper.swift", "public func a() {}\n");
            string? Key() => SwiftWrapperObjectCache.Key("swiftc -c", new[] { source }, new[] { deps });

            var original = Key();
            Assert.NotNull(original);

            // The linked framework's bytes change.
            var time = File.GetLastWriteTimeUtc(first);
            File.WriteAllText(first, "bbbc");
            File.SetLastWriteTimeUtc(first, time);
            var bytesChanged = Key();
            Assert.NotEqual(original, bytesChanged);

            // The link is pointed at another build.
            Directory.Delete(link);
            Directory.CreateSymbolicLink(link, Path.Combine(_dir, "builds/two/Dep.framework"));
            Assert.NotEqual(bytesChanged, Key());

            // A link back up the tree is walked once, not forever.
            Directory.CreateSymbolicLink(Path.Combine(deps, "Loop"), deps);
            Assert.NotNull(Key());
        }

        [Fact]
        public void Key_TellsApartLinksWhoseTargetsMatchOnlyBeforeTheirLinksResolve()
        {
            // a/jump/../Dep.framework reads as a/Dep.framework, but the file system resolves jump first and
            // reaches b/Dep.framework.
            Write("a/Dep.framework/Dep", "aaaa");
            var reached = Write("b/Dep.framework/Dep", "bbbb");
            Directory.CreateDirectory(Path.Combine(_dir, "b/leaf"));
            Directory.CreateSymbolicLink(Path.Combine(_dir, "a/jump"), Path.Combine(_dir, "b/leaf"));
            var deps = Path.Combine(_dir, "deps");
            Directory.CreateDirectory(deps);
            Directory.CreateSymbolicLink(Path.Combine(deps, "One.framework"), Path.Combine(_dir, "a/Dep.framework"));
            Directory.CreateSymbolicLink(Path.Combine(deps, "Two.framework"), Path.Combine(_dir, "a/jump/../Dep.framework"));
            var source = Write("build/Wrapper.swift", "public func a() {}\n");
            string? Key() => SwiftWrapperObjectCache.Key("swiftc -c", new[] { source }, new[] { deps });

            var original = Key();
            Assert.NotNull(original);
            var time = File.GetLastWriteTimeUtc(reached);
            File.WriteAllText(reached, "bbbc");
            File.SetLastWriteTimeUtc(reached, time);
            Assert.NotEqual(original, Key());
        }

        [Fact]
        public void InvokeSwiftCompiler_DoesNotRememberACompileWhoseInputsMovedWhileItRan()
        {
            var source = Write("build/Wrapper.swift", "public func a() {}\n");
            var runner = new ObjectWritingRunner(WeakFoundation, WeakFoundation)
            {
                // Another writer rewrites the source while the compile reads it.
                DuringCompile = () => File.WriteAllText(source, "public func b() {}\n"),
            };
            var module = "Moved" + Guid.NewGuid().ToString("N");

            void Compile(string output) => SwiftWrapperCompiler.InvokeSwiftCompiler(
                new List<string> { source }, Path.Combine(_dir, output, "Binary"), module,
                "arm64-apple-ios15.0-simulator", "/sdk/iPhoneSimulator.sdk", Path.Combine(_dir, "fw"),
                runner, NullLogger.Instance);

            Compile("out1");
            runner.DuringCompile = null;
            File.WriteAllText(source, "public func a() {}\n");
            Compile("out2");
            Assert.Equal(2, runner.Compiles.Count);
        }

        [Fact]
        public void ObjectPaths_NameEachObjectAfterItsSource_AndKeepEveryObjectApart()
        {
            var objects = SwiftWrapperObjectCache.ObjectPaths(
                new[] { "/a/Wrapper.swift", "/b/Wrapper.swift", "/a/Other.swift" }, "/objects");
            Assert.Equal(new[] { "/objects/Wrapper.o", "/objects/Wrapper-1.o", "/objects/Other.o" }, objects);

            // A numbered name that another source already holds, on a volume that ignores case.
            objects = SwiftWrapperObjectCache.ObjectPaths(
                new[] { "/a/Foo.swift", "/a/foo-1.swift", "/a/foo.swift" }, "/objects");
            Assert.Equal(3, objects.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        }

        /// <summary>
        /// Acts as swiftc does for the two steps: the compile writes each object its output file map
        /// names, the link writes its <c>-o</c> image. <c>otool -l</c> answers from the given queue.
        /// </summary>
        private sealed class ObjectWritingRunner(params string[] otoolResponses) : ICommandRunner
        {
            private readonly Queue<string> _otool = new(otoolResponses);

            public List<string> Compiles { get; } = new();
            public List<string> Links { get; } = new();
            public HashSet<string> WrittenObjects { get; } = new(StringComparer.Ordinal);
            public bool FailNextCompile { get; set; }
            public Action? DuringCompile { get; set; }

            public (int ExitCode, string StdOut, string StdErr) Run(string command, string arguments, int timeoutMs = 30000)
            {
                if (arguments.StartsWith("swiftc -c ", StringComparison.Ordinal))
                {
                    Compiles.Add(arguments);
                    DuringCompile?.Invoke();
                    if (FailNextCompile)
                    {
                        FailNextCompile = false;
                        return (1, "", "Wrapper.swift:1:1: error: boom");
                    }
                    var map = Regex.Match(arguments, "-output-file-map \"([^\"]+)\"").Groups[1].Value;
                    using var document = JsonDocument.Parse(File.ReadAllText(map));
                    foreach (var entry in document.RootElement.EnumerateObject())
                    {
                        var path = entry.Value.GetProperty("object").GetString()!;
                        File.WriteAllText(path, "object");
                        WrittenObjects.Add(path);
                    }
                    return (0, "", "");
                }
                if (arguments.StartsWith("swiftc -emit-library ", StringComparison.Ordinal))
                {
                    Links.Add(arguments);
                    var output = Regex.Match(arguments, "-o \"([^\"]+)\"").Groups[1].Value;
                    Directory.CreateDirectory(Path.GetDirectoryName(output)!);
                    File.WriteAllBytes(output, new byte[] { 0xCF, 0xFA, 0xED, 0xFE });
                    return (0, "", "");
                }
                if (arguments.StartsWith("otool -l", StringComparison.Ordinal))
                    return (0, _otool.Count > 0 ? _otool.Dequeue() : "", "");
                return (0, "", "");
            }
        }
    }
}
