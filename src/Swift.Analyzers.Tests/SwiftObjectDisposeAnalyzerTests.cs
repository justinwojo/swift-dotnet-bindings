// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Testing;
using Microsoft.CodeAnalysis.Testing;
using Xunit;

namespace Swift.Analyzers.Tests;

using AnalyzerTest = CSharpAnalyzerTest<SwiftObjectDisposeAnalyzer, DefaultVerifier>;

public class SwiftObjectDisposeAnalyzerTests
{
    /// <summary>
    /// Mock ISwiftObject interface and FooProxy class that tests compile against.
    /// The analyzer resolves types via semantic model, so these must be present.
    /// </summary>
    private const string MockTypes = @"
using System;

namespace Swift.Runtime
{
    public interface ISwiftObject : IDisposable
    {
    }

    public interface ISwiftStruct : ISwiftObject
    {
    }

    public sealed class SwiftDisposeScope : IDisposable
    {
        public void Dispose() { }
    }
}

public class FooProxy : Swift.Runtime.ISwiftObject
{
    public void Dispose() { }
}

public class StructProxy : Swift.Runtime.ISwiftStruct
{
    public void Dispose() { }
}

public class DerivedProxy : FooProxy
{
}

public class RegularDisposable : IDisposable
{
    public void Dispose() { }
}
";

    [Fact]
    public Task Locals_RequireDisposalOnlyForSwiftObjects() => RunAsync("""
        public class TestCases
        {
            public void UndisposedClassLocal()
            {
                var {|#0:x = new FooProxy()|};
            }

            public void UndisposedStructLocal()
            {
                var {|#1:x = new StructProxy()|};
            }

            public void DerivedClassType()
            {
                var {|#2:x = new DerivedProxy()|};
            }

            public void NonSwiftObject()
            {
                var x = new RegularDisposable();
            }
        }
        """, "x", "x", "x");

    [Fact]
    public Task Cleanup_MustHappenOnEveryPath() => RunAsync("""
        public class TestCases
        {
            public void UsingDeclaration()
            {
                using var x = new FooProxy();
            }

            public void UsingStatement()
            {
                using (var x = new FooProxy())
                {
                }
            }

            public void ExplicitDispose()
            {
                var x = new FooProxy();
                x.Dispose();
            }

            public void ConditionalDispose(bool flag)
            {
                var {|#0:x = new FooProxy()|};
                if (flag) x.Dispose();
            }

            public void ConditionalDisposeInBlock(bool flag)
            {
                var {|#1:x = new FooProxy()|};
                if (flag)
                {
                    x.Dispose();
                }
            }

            public void TryFinallyDispose()
            {
                var x = new FooProxy();
                try
                {
                    // use x
                }
                finally
                {
                    x.Dispose();
                }
            }
        }
        """, "x", "x");

    [Fact]
    public Task Ownership_TransfersOnReturnButNotOnAnOrdinaryCall() => RunAsync("""
        public class TestCases
        {
            public FooProxy ReturnedValue()
            {
                var x = new FooProxy();
                return x;
            }

            public void PassedToMethod()
            {
                var {|#0:x = new FooProxy()|};
                SomeMethod(x);
            }

            private void SomeMethod(FooProxy p) { }
        }
        """, "x");

    [Fact]
    public Task SwiftDisposeScope_ProtectsOnlyTheLocalsItEncloses() => RunAsync("""
        public class TestCases
        {
            public void InsideSwiftDisposeScopeUsingDeclaration()
            {
                using var scope = new Swift.Runtime.SwiftDisposeScope();
                var x = new FooProxy();
            }

            public void InsideSwiftDisposeScopeUsingStatement()
            {
                using (new Swift.Runtime.SwiftDisposeScope())
                {
                    var x = new FooProxy();
                }
            }

            public void InsideSwiftDisposeScopeUsingStatementWithDecl()
            {
                using (var scope = new Swift.Runtime.SwiftDisposeScope())
                {
                    var x = new FooProxy();
                }
            }

            public void NestedInsideSwiftDisposeScope()
            {
                using (new Swift.Runtime.SwiftDisposeScope())
                {
                    var x = new FooProxy();
                    if (true)
                    {
                        var y = new FooProxy();
                    }
                }
            }

            public void InsideSwiftDisposeScopeNestedBlock(bool cond)
            {
                using var scope = new Swift.Runtime.SwiftDisposeScope();
                if (cond)
                {
                    var x = new FooProxy();
                }
            }

            public void OutsideSwiftDisposeScope()
            {
                var {|#0:x = new FooProxy()|};
                using var scope = new Swift.Runtime.SwiftDisposeScope();
                var y = new FooProxy();
            }
        }
        """, "x");

    [Fact]
    public async Task UndisposedAnyErrorLocal_ReportsInfo()
    {
        // Swift.Runtime ships AnyError as `sealed class AnyError : ISwiftObject` so an `any Error`
        // wrapper that owns a Swift box's +1 must trip SB1001 when left undisposed, exactly like a
        // generated proxy. Mirror that shape (sealed, ISwiftObject, Swift.Foundation) to lock the
        // contract in — AnyError is a runtime type, not generated, so nothing else guards it.
        var testCode = @"
using System;
using Swift.Foundation;
namespace Swift.Runtime { public interface ISwiftObject : IDisposable { } }
namespace Swift.Foundation { public sealed class AnyError : Swift.Runtime.ISwiftObject { public void Dispose() { } } }
public class TestClass
{
    public void Method()
    {
        var e = new AnyError();
    }
}
";

        // AnyError implements ISwiftObject (class type) — Info severity. "AnyError" is 8 chars, so
        // the declarator span ends at the same column as the FooProxy case.
        var expected = new DiagnosticResult(SwiftObjectDisposeAnalyzer.DiagnosticId, DiagnosticSeverity.Info)
            .WithSpan(10, 13, 10, 31)
            .WithArguments("e");

        var test = new AnalyzerTest
        {
            TestCode = testCode,
            ExpectedDiagnostics = { expected },
        };

        await test.RunAsync();
    }

    private static Task RunAsync(string source, params string[] undisposedLocals)
    {
        var test = new AnalyzerTest { TestCode = MockTypes + "\n" + source };
        for (var i = 0; i < undisposedLocals.Length; i++)
        {
            test.ExpectedDiagnostics.Add(new DiagnosticResult(SwiftObjectDisposeAnalyzer.DiagnosticId, DiagnosticSeverity.Info)
                .WithLocation(i)
                .WithArguments(undisposedLocals[i]));
        }
        return test.RunAsync();
    }
}
