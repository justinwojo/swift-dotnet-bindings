// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.KeyPath;

/// <summary>
/// End-to-end IN-path tests for the typed KeyPath singletons. Where
/// <see cref="KeyPathFoundationTests"/> exercises the OUT path (Swift returns a
/// KeyPath, C# adopts), this class exercises the IN path (C# originates a KeyPath
/// from a generator-emitted Swift trampoline, passes it to a Swift consumer).
///
/// <para>What this exercises:</para>
/// <list type="bullet">
///   <item>Container existence — generated <c>MockBookSession4LibraryFilterKeyPaths</c>
///   surface compiles and resolves singletons for every emittable property.</item>
///   <item>Lazy initialisation — first access calls the trampoline; subsequent
///   accesses return the cached singleton (Lazy&lt;T&gt;.Value contract).</item>
///   <item>Writable flavor selection — <c>var</c> properties surface as
///   <c>WritableKeyPath&lt;TRoot, TValue&gt;</c>; <c>let</c> properties (none in this
///   fixture; the design doc's <c>defaultFilter</c> is a static, not stored) would
///   surface as <c>KeyPath</c>.</item>
///   <item>Two-conformer separation — same property name on two distinct
///   conformers (<c>MockBookSession4.title</c> vs <c>MockMovieSession4.title</c>)
///   surfaces as two distinct singletons with different static <c>TRoot</c>.</item>
///   <item>Value-equality across uses — the Swift compiler interns KeyPath
///   instances per descriptor, but our contract is value-equality via
///   <c>AnyKeyPath.==</c>; both first- and second-access singletons compare
///   equal.</item>
///   <item>Round-trip through a Swift consumer — calling
///   <c>MockBookSession4Consumer.ReadTitle(filter, kp)</c> with the singleton
///   reads the correct value from the bag, proving the IN-path marshalling
///   contract is sound.</item>
///   <item>Optional &amp; primitive Value composition — <c>Year</c> (<c>Int</c>) and
///   <c>IsFiction</c> (<c>Bool</c>) singletons resolve and read through cleanly.</item>
/// </list>
///
/// <para>Pointer identity is intentionally NOT asserted; the contract is
/// value-equality only (cross-module compilation can produce distinct AnyKeyPath
/// instances for the same descriptor).</para>
/// </summary>
public class KeyPathSingletonTests : TestBase
{
    public KeyPathSingletonTests(TestResults results) : base(results) { }

    public void TestSingleton_ConcurrentFirstAccess_NoCrash()
    {
        // Run before other methods in this class access Title so the workers race its initialization.
        const int threadCount = 8;
        using var barrier = new System.Threading.Barrier(threadCount);
        var results = new global::Swift.WritableKeyPath<MockBookSession4.LibraryFilter, string>?[threadCount];
        var threads = new System.Threading.Thread[threadCount];
        for (int i = 0; i < threadCount; i++)
        {
            int idx = i;
            threads[idx] = new System.Threading.Thread(() =>
            {
                barrier.SignalAndWait();
                results[idx] = MockBookSession4LibraryFilterKeyPaths.Title;
            });
            threads[idx].Start();
        }
        foreach (var t in threads) t.Join();

        for (int i = 0; i < threadCount; i++)
            AssertNotNull(results[i], $"Thread {i}: singleton resolved non-null");
        for (int i = 1; i < threadCount; i++)
            AssertTrue(ReferenceEquals(results[0], results[i]),
                $"Thread {i}: same singleton instance as thread 0 (Lazy<T> publishing)");
    }

    public void TestSingleton_ReadTitle_RoundTripsThroughSwiftConsumer()
    {
        using var filter = new MockBookSession4.LibraryFilter("Pride and Prejudice", 1813, true);
        var title = MockBookSession4LibraryFilterKeyPaths.Title;
        AssertNotNull(title, "Book.Title: singleton");
        AssertFalse(title.IsInvalid, "Book.Title: valid handle");
        AssertTrue(title is global::Swift.WritableKeyPath<MockBookSession4.LibraryFilter, string>,
            "Book.Title: mutable property exposes a WritableKeyPath");
        AssertTrue(title is global::Swift.KeyPath<MockBookSession4.LibraryFilter, string>, "Book.Title: typed path");
        AssertTrue(title is global::Swift.PartialKeyPath<MockBookSession4.LibraryFilter>, "Book.Title: partial path");
        AssertTrue(title is global::Swift.AnyKeyPath, "Book.Title: erased path");
        AssertEqual("Pride and Prejudice", MockBookSession4Consumer.ReadTitle(filter, title), "Book.Title: Swift read");

        var year = MockBookSession4LibraryFilterKeyPaths.Year;
        AssertNotNull(year, "Book.Year: singleton");
        AssertFalse(year.IsInvalid, "Book.Year: valid handle");
        AssertEqual<nint>(1813, MockBookSession4Consumer.ReadYear(filter, year), "Book.Year: Swift Int read");

        var fiction = MockBookSession4LibraryFilterKeyPaths.IsFiction;
        AssertNotNull(fiction, "Book.IsFiction: singleton");
        AssertFalse(fiction.IsInvalid, "Book.IsFiction: valid handle");
        AssertTrue(MockBookSession4Consumer.ReadIsFiction(filter, fiction), "Book.IsFiction: Swift Bool read");
    }

    public void TestMovieSingleton_ReadTitle_RoundTripsThroughSwiftConsumer()
    {
        using var filter = new MockMovieSession4.LibraryFilter("Casablanca", 102);
        var title = MockMovieSession4LibraryFilterKeyPaths.Title;
        AssertTrue(title is global::Swift.KeyPath<MockMovieSession4.LibraryFilter, string>, "Movie.Title: typed path");
        AssertEqual("Casablanca", MockMovieSession4Consumer.ReadTitle(filter, title), "Movie.Title: Swift read");

        var runtime = MockMovieSession4LibraryFilterKeyPaths.RuntimeMinutes;
        AssertNotNull(runtime, "Movie.RuntimeMinutes: singleton");
        AssertFalse(runtime.IsInvalid, "Movie.RuntimeMinutes: valid handle");
        AssertEqual<nint>(102, MockMovieSession4Consumer.ReadRuntimeMinutes(filter, runtime), "Movie.RuntimeMinutes: Swift Int read");
    }

    public void TestSingleton_SwiftSidedEquality_OnSamePath()
    {
        var book = MockBookSession4LibraryFilterKeyPaths.Title;
        var repeatedBook = MockBookSession4LibraryFilterKeyPaths.Title;
        var movie = MockMovieSession4LibraryFilterKeyPaths.Title;
        AssertTrue(ReferenceEquals(book, repeatedBook), "Book.Title: repeat returns the cached wrapper");
        AssertTrue(book.Equals(repeatedBook), "Book.Title: repeated path compares equal");
        AssertEqual(book.GetHashCode(), repeatedBook.GetHashCode(), "Book.Title: hash is stable across accesses");
        AssertTrue(MockBookSession4Consumer.SamePath(book, repeatedBook), "Book.Title: Swift compares the repeated path equal");

        global::Swift.AnyKeyPath bookPath = book;
        global::Swift.AnyKeyPath moviePath = movie;
        AssertFalse(bookPath.Equals(moviePath), "Book.Title and Movie.Title: different roots compare unequal");
    }
}
