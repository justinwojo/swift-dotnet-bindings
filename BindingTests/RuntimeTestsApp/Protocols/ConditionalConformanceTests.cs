// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Protocols;

/// <summary>
/// Pairs with <c>BindingTests/Sources/SwiftBindingsTestLib/Protocols/ConditionalConformances.swift</c>.
/// Whether a generic type's conformance is conditional is read from the where-clause of the
/// declaration in the module interface. An unconditional conformance is declared on the open generic
/// type, so any instantiation uses Swift's witness; one with a where-clause stays undeclared, since an
/// instantiation outside the condition has no witness to call.
/// </summary>
public class ConditionalConformanceTests : TestBase
{
    public ConditionalConformanceTests(TestResults results) : base(results) { }

    public void TestAnUnconditionalExtensionConformanceIsDeclared()
    {
        AssertTrue(typeof(IEquatable<UnconditionalBox<int>>).IsAssignableFrom(typeof(UnconditionalBox<int>)), "UnconditionalBox is IEquatable");
        AssertTrue(typeof(global::Swift.ISwiftEncodable).IsAssignableFrom(typeof(UnconditionalBox<int>)), "UnconditionalBox is ISwiftEncodable");
        AssertTrue(typeof(global::Swift.ISwiftDecodable).IsAssignableFrom(typeof(UnconditionalBox<int>)), "UnconditionalBox is ISwiftDecodable");

        for (int i = 0; i < 8; i++)
        {
            using var a = new UnconditionalBox<int>(count: i);
            using var b = new UnconditionalBox<int>(count: i);
            using var c = new UnconditionalBox<int>(count: i + 1);
            AssertTrue(a.Equals(b), $"iter {i}: Swift's == on equal counts");
            AssertFalse(a.Equals(c), $"iter {i}: Swift's == on different counts");
            AssertEqual($"{{\"count\":{i}}}", TestLibFunctions.ConditionalConformanceJSON(a), $"iter {i}: Swift's encode(to:)");
        }
    }

    public void TestAnUnconditionalDeclarationConformanceIsDeclared()
    {
        AssertTrue(typeof(IEquatable<UnconditionalTally<string>>).IsAssignableFrom(typeof(UnconditionalTally<string>)), "UnconditionalTally is IEquatable");
        AssertTrue(typeof(global::Swift.ISwiftEncodable).IsAssignableFrom(typeof(UnconditionalTally<string>)), "UnconditionalTally is ISwiftEncodable");

        using var a = new UnconditionalTally<string>(count: 4);
        using var b = new UnconditionalTally<string>(count: 4);
        AssertTrue(a.Equals(b), "Swift's == ignores the unconstrained parameter");
        AssertEqual("{\"count\":4}", TestLibFunctions.ConditionalConformanceJSON(a), "Swift's encode(to:)");
    }

    public void TestAWhereClauseConformanceStaysUndeclared()
    {
        AssertFalse(typeof(IEquatable<ConditionalBox<int>>).IsAssignableFrom(typeof(ConditionalBox<int>)), "ConditionalBox is not IEquatable");
        AssertFalse(typeof(global::Swift.ISwiftEncodable).IsAssignableFrom(typeof(ConditionalBox<int>)), "ConditionalBox is not ISwiftEncodable");
        AssertFalse(typeof(global::Swift.ISwiftDecodable).IsAssignableFrom(typeof(ConditionalBox<int>)), "ConditionalBox is not ISwiftDecodable");

        using var box = new ConditionalBox<int>(item: 3);
        AssertEqual(3, box.Item, "the type itself still binds");
    }

    /// <summary>
    /// A conformance spelled through a type alias of <c>Codable</c> holds for every <c>T</c> as one
    /// spelled directly does; it used to stay undeclared, so the value could not reach an
    /// <c>any Encodable</c> parameter.
    /// </summary>
    public void TestAConformanceThroughATypeAliasIsDeclared()
    {
        AssertTrue(typeof(global::Swift.ISwiftEncodable).IsAssignableFrom(typeof(AliasedCodableBox<int>)), "AliasedCodableBox is ISwiftEncodable");
        AssertTrue(typeof(global::Swift.ISwiftDecodable).IsAssignableFrom(typeof(AliasedCodableBox<int>)), "AliasedCodableBox is ISwiftDecodable");
        AssertTrue(typeof(global::Swift.ISwiftEncodable).IsAssignableFrom(typeof(AliasedStoredBox<string>)), "AliasedStoredBox is ISwiftEncodable");
        AssertTrue(typeof(global::Swift.ISwiftDecodable).IsAssignableFrom(typeof(AliasedStoredBox<string>)), "AliasedStoredBox is ISwiftDecodable");

        for (int i = 0; i < 8; i++)
        {
            using var box = new AliasedCodableBox<int>(count: i);
            AssertEqual($"{{\"count\":{i}}}", TestLibFunctions.ConditionalConformanceJSON(box), $"iter {i}: Swift's encode(to:) through the alias");
        }
        using var stored = new AliasedStoredBox<string>(count: 9);
        AssertEqual("{\"count\":9}", TestLibFunctions.ConditionalConformanceJSON(stored), "Swift's encode(to:) through an alias of an alias");
    }

    public void TestAWhereClauseConformanceThroughATypeAliasStaysUndeclared()
    {
        AssertFalse(typeof(global::Swift.ISwiftEncodable).IsAssignableFrom(typeof(AliasedConditionalBox<int>)), "AliasedConditionalBox is not ISwiftEncodable");

        using var box = new AliasedConditionalBox<int>(item: 5);
        AssertEqual(5, box.Item, "the type itself still binds");
    }
}
