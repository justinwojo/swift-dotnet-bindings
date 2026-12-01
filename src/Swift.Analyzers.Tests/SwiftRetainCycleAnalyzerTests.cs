// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using Microsoft.CodeAnalysis.CSharp.Testing;
using Microsoft.CodeAnalysis.Testing;
using Xunit;

namespace Swift.Analyzers.Tests;

using AnalyzerTest = CSharpAnalyzerTest<SwiftRetainCycleAnalyzer, DefaultVerifier>;

/// <summary>
/// Tests for SB1002 (<see cref="SwiftRetainCycleAnalyzer"/>): a callback handed to a Swift-backed
/// object that captures that same object forms an unbreakable cross-heap retain cycle. The analyzer
/// fires on the self-capturing lambda and points the consumer at
/// <c>Swift.Runtime.WeakSwiftReference&lt;T&gt;</c>.
/// </summary>
public class SwiftRetainCycleAnalyzerTests
{
    /// <summary>
    /// Mock ISwiftObject, a Swift-backed proxy exposing a stored-callback setter + an instance
    /// method, WeakSwiftReference (the prescribed fix), and a plain class (negative control).
    /// </summary>
    private const string MockTypes = @"
using System;

namespace Swift.Runtime
{
    public interface ISwiftObject : IDisposable
    {
    }

    public sealed class WeakSwiftReference<T> where T : class, ISwiftObject
    {
        public WeakSwiftReference(T target) { }
        public T Target => throw new NotImplementedException();
    }
}

public class FooProxy : Swift.Runtime.ISwiftObject
{
    public void SetCallback(Action callback) { }
    public Action Handler { get; set; }
    public void DoWork() { }
    public void Dispose() { }
}

public class RegularClass
{
    public void SetCallback(Action callback) { }
    public void DoWork() { }
}

public class Owner
{
    public FooProxy Service { get; set; }
    public static FooProxy Shared { get; set; }
}
";

    [Fact]
    public Task CallbackArguments_CatchSelfCaptureAcrossDelegateSyntax() => RunAsync("""
        public class TestCases
        {
            public void SelfCapturingCallback()
            {
                var obj = new FooProxy();
                obj.SetCallback({|SB1002:() => obj.DoWork()|});
            }

            public void SelfCapturingAnonymousMethod()
            {
                var obj = new FooProxy();
                obj.SetCallback({|SB1002:delegate { obj.DoWork(); }|});
            }

            public void SelfCapturingCallbackDelegateCastArgument()
            {
                var obj = new FooProxy();
                obj.SetCallback((Action)({|SB1002:() => obj.DoWork()|}));
            }
        }
        """);

    [Fact]
    public Task StoredCallbacks_OnlyStrongSelfCaptureCreatesACycle() => RunAsync("""
        public class TestCases
        {
            public void SelfCapturingStoredProperty()
            {
                var obj = new FooProxy();
                obj.Handler = {|SB1002:() => obj.DoWork()|};
            }

            public void SelfCapturingStoredPropertyDelegateCast()
            {
                var obj = new FooProxy();
                obj.Handler = (Action)({|SB1002:() => obj.DoWork()|});
            }

            public void SelfCapturingStoredPropertyParenthesized()
            {
                var obj = new FooProxy();
                obj.Handler = ({|SB1002:() => obj.DoWork()|});
            }

            public void StoredPropertyWeakBroken()
            {
                var obj = new FooProxy();
                var weak = new Swift.Runtime.WeakSwiftReference<FooProxy>(obj);
                obj.Handler = () => weak.Target.DoWork();
            }

            public void StoredPropertyCapturesDifferentObject()
            {
                var a = new FooProxy();
                var b = new FooProxy();
                a.Handler = () => b.DoWork();
            }
        }
        """);

    [Fact]
    public Task PropertyReceivers_DistinguishInstanceStorageFromStaticStorage() => RunAsync("""
        public class TestCases
        {
            public void SelfCapturingCallbackPropertyReceiver()
            {
                var owner = new Owner();
                owner.Service.Handler = {|SB1002:() => owner.Service.DoWork()|};
            }

            public void SelfCapturingCallbackStaticPropertyReceiver()
            {
                Owner.Shared.Handler = () => Owner.Shared.DoWork();
            }
        }
        """);

    [Fact]
    public Task CallbackArguments_ExcludeWeakUnrelatedAndNonSwiftReceivers() => RunAsync("""
        public class TestCases
        {
            public void WeakReferenceBroken()
            {
                var obj = new FooProxy();
                var weak = new Swift.Runtime.WeakSwiftReference<FooProxy>(obj);
                obj.SetCallback(() => weak.Target.DoWork());
            }

            public void StaticLambda()
            {
                var obj = new FooProxy();
                obj.SetCallback(static () => { });
            }

            public void NonSwiftObjectReceiver()
            {
                var obj = new RegularClass();
                obj.SetCallback(() => obj.DoWork());
            }

            public void CallbackCapturesDifferentObject()
            {
                var a = new FooProxy();
                var b = new FooProxy();
                a.SetCallback(() => b.DoWork());
            }
        }
        """);

    private static Task RunAsync(string source) =>
        new AnalyzerTest { TestCode = MockTypes + "\n" + source }.RunAsync();
}
