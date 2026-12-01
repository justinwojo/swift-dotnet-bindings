// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Generics;

/// <summary>
/// Runtime gate for <c>WhereOnlyOverloads.swift</c>: overloads with the same labels and parameter
/// types that differ only in their generic parameter's constraint. Each once lost its own parameter
/// name to the shared argument label (<c>@for</c>). Every call passes its argument by the overload's
/// own Swift parameter name, so a lost name fails the build of this app, and each call checks it
/// reached the overload it names.
/// </summary>
public class WhereOnlyOverloadTests : TestBase
{
    public WhereOnlyOverloadTests(TestResults results) : base(results) { }

    public void TestWhereClauseOverloadsKeepTheirOwnParameterNames()
    {
        var key = new WhereOnlySigningKey(seed: 3);
        AssertEqual(3006L, key.Signature(data: new byte[] { 1, 2, 3 }).Value, "data overload takes `data`");
        AssertEqual(300009L, key.Signature(digest: new WhereOnlyHash(digestWord: 9)).Value, "digest overload takes `digest`");
        AssertEqual(300042L, key.Signature(digest: new WhereOnlyLongHash(high: 4, low: 2)).Value, "every digest specialization takes `digest`");
    }

    public void TestInlineConstraintOverloadsKeepTheirOwnParameterNames()
    {
        var key = new WhereOnlySigningKey(seed: 2);
        AssertTrue(key.IsValidSignature(signature: new WhereOnlySignature(value: 2007), data: new byte[] { 7 }), "data check takes `data`");
        AssertTrue(key.IsValidSignature(signature: new WhereOnlySignature(value: 200004), digest: new WhereOnlyHash(digestWord: 4)), "digest check takes `digest`");
        AssertFalse(key.IsValidSignature(signature: new WhereOnlySignature(value: 2004), digest: new WhereOnlyHash(digestWord: 4)), "digest check reaches the digest overload");
    }
}
