// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.KeyPath;

/// <summary>
/// Protocol-bag variant of <see cref="KeyPathSingletonTests"/>. Where the original
/// fixture pins a <c>typealias</c> to a NESTED concrete struct
/// (<c>MockBookSession4.LibraryFilter</c>), this fixture pins to a MODULE-SCOPE
/// PROTOCOL — the shape MusicKit exposes through
/// <c>typealias LibraryFilter = MusicKit.LibraryAlbumFilter</c>.
///
/// <para>The emitter broadening for this shape lives in two places:</para>
/// <list type="number">
///   <item><see cref="KeyPathSingletonEmitter.FindBagDecl"/> branches 3 &amp; 4 resolve
///   typealiases that target module-scope types in addition to nested types.</item>
///   <item><c>IsEmittableBag</c> + <c>WhyPropertyNotEmittable</c> accept
///   <c>ProtocolDecl</c> bags whose property requirements have no storage
///   (<c>allowAbstract = true</c>) — Swift's <c>\Protocol.requirement</c> KeyPath
///   literal compiles and resolves through the conformer's witness table at
///   use time.</item>
/// </list>
///
/// <para>These tests cover end-to-end:</para>
/// <list type="bullet">
///   <item>Protocol-rooted singleton emission — <c>Title</c> resolves to
///   <c>KeyPath&lt;IProtocolBag_BookFilter, string&gt;</c>, not a generic stub.</item>
///   <item>Round-trip through a Swift consumer — the C# singleton's
///   <c>AnyKeyPath</c> handle is cast back to typed <c>KeyPath&lt;P, V&gt;</c> on
///   the Swift side and dispatched against a concrete witness instance via
///   <c>(filter as P)[keyPath: kp]</c>.</item>
///   <item>Two-conformer separation — <c>ProtocolBag_Book.Filter</c> resolves to
///   <c>ProtocolBag_BookFilter</c>; <c>ProtocolBag_Movie.Filter</c> resolves to
///   <c>ProtocolBag_MovieFilter</c>. Same property name (<c>title</c>) surfaces
///   as two distinct singletons.</item>
///   <item>Value-equality across uses — <c>AnyKeyPath.==</c> on the same
///   protocol-rooted singleton returns true through the Swift-side dispatch.</item>
///   <item>Optional value type composition — <c>Rating</c> projects to
///   <c>KeyPath&lt;IProtocolBag_BookFilter, nint?&gt;</c> and reads through cleanly,
///   exercising the Optional-projection path on a protocol-rooted bag.</item>
/// </list>
///
/// <para>The consumer's <c>filter</c> parameter takes the CONCRETE impl type
/// (<c>ProtocolBag_BookFilterImpl</c>, not the protocol existential
/// <c>ProtocolBag_BookFilter</c>). The Swift body upcasts to the protocol before
/// the KeyPath read so the witness-table dispatch fires. This is the
/// workaround for the <c>any P</c>-as-direct-parameter gate; broadening that
/// gate (or admitting <c>KeyPath&lt;any P, V&gt;</c> into the bound-generic
/// container allowlist) is a separate follow-up captured in the roadmap.</para>
/// </summary>
public class KeyPathProtocolBagTests : TestBase
{
    public KeyPathProtocolBagTests(TestResults results) : base(results) { }

    public void TestSingleton_ReadTitle_RoundTripsThroughSwiftConsumer()
    {
        using var filter = new ProtocolBag_BookFilterImpl(
            title: "Pride and Prejudice", year: 1813, isFiction: true, rating: 4);
        var title = ProtocolBag_BookProtocolBag_BookFilterKeyPaths.Title;
        AssertNotNull(title, "Book.Title: singleton");
        AssertFalse(title.IsInvalid, "Book.Title: valid handle");
        AssertTrue(title is global::Swift.KeyPath<IProtocolBag_BookFilter, string>, "Book.Title: typed path");
        AssertTrue(title is global::Swift.PartialKeyPath<IProtocolBag_BookFilter>, "Book.Title: partial path");
        AssertTrue(title is global::Swift.AnyKeyPath, "Book.Title: erased path");
        AssertFalse(title is global::Swift.WritableKeyPath<IProtocolBag_BookFilter, string>, "Book.Title: read-only requirement");
        AssertEqual("Pride and Prejudice", ProtocolBag_BookConsumer.ReadTitle(filter, title),
            "Book.Title: Swift witness dispatch reads the title");

        var year = ProtocolBag_BookProtocolBag_BookFilterKeyPaths.Year;
        AssertNotNull(year, "Book.Year: singleton");
        AssertFalse(year.IsInvalid, "Book.Year: valid handle");
        AssertEqual<nint>(1813, ProtocolBag_BookConsumer.ReadYear(filter, year), "Book.Year: reads Swift Int");

        var fiction = ProtocolBag_BookProtocolBag_BookFilterKeyPaths.IsFiction;
        AssertNotNull(fiction, "Book.IsFiction: singleton");
        AssertFalse(fiction.IsInvalid, "Book.IsFiction: valid handle");
        AssertTrue(ProtocolBag_BookConsumer.ReadIsFiction(filter, fiction), "Book.IsFiction: reads Swift Bool");
    }

    public void TestSingleton_ReadRating_Some_RoundTripsThroughSwiftConsumer()
    {
        var rating = ProtocolBag_BookProtocolBag_BookFilterKeyPaths.Rating;
        AssertNotNull(rating, "Book.Rating: singleton");
        AssertFalse(rating.IsInvalid, "Book.Rating: valid handle");
        AssertTrue(rating is global::Swift.KeyPath<IProtocolBag_BookFilter, nint?>, "Book.Rating: optional value type");

        using var rated = new ProtocolBag_BookFilterImpl(title: "Rated", year: 2000, isFiction: true, rating: 4);
        var some = ProtocolBag_BookConsumer.ReadRating(rated, rating);
        AssertTrue(some.HasValue, "Book.Rating with some: value is present");
        AssertEqual<nint>(4, some!.Value, "Book.Rating with some: Swift reads payload");

        using var unrated = new ProtocolBag_BookFilterImpl(title: "Unrated", year: 2000, isFiction: false, rating: null);
        AssertFalse(ProtocolBag_BookConsumer.ReadRating(unrated, rating).HasValue, "Book.Rating with nil: no value");
    }

    public void TestMovieSingleton_ReadTitle_RoundTripsThroughSwiftConsumer()
    {
        using var filter = new ProtocolBag_MovieFilterImpl(title: "Casablanca", runtimeMinutes: 102);

        var title = ProtocolBag_MovieProtocolBag_MovieFilterKeyPaths.Title;
        AssertNotNull(title, "Movie.Title: singleton");
        AssertFalse(title.IsInvalid, "Movie.Title: valid handle");
        AssertTrue(title is global::Swift.KeyPath<IProtocolBag_MovieFilter, string>, "Movie.Title: typed path");
        AssertEqual("Casablanca", ProtocolBag_MovieConsumer.ReadTitle(filter, title), "Movie.Title: Swift reads title");

        var runtime = ProtocolBag_MovieProtocolBag_MovieFilterKeyPaths.RuntimeMinutes;
        AssertNotNull(runtime, "Movie.RuntimeMinutes: singleton");
        AssertFalse(runtime.IsInvalid, "Movie.RuntimeMinutes: valid handle");
        AssertEqual<nint>(102, ProtocolBag_MovieConsumer.ReadRuntimeMinutes(filter, runtime),
            "Movie.RuntimeMinutes: Swift reads duration");
    }

    public void TestSingleton_SwiftSidedEquality_OnSamePath()
    {
        var book = ProtocolBag_BookProtocolBag_BookFilterKeyPaths.Title;
        var repeatedBook = ProtocolBag_BookProtocolBag_BookFilterKeyPaths.Title;
        var movie = ProtocolBag_MovieProtocolBag_MovieFilterKeyPaths.Title;
        AssertTrue(ReferenceEquals(book, repeatedBook), "Book.Title: repeated access returns the cached wrapper");
        AssertTrue(book.Equals(repeatedBook), "Book.Title: repeated access returns an equal path");
        AssertEqual(book.GetHashCode(), repeatedBook.GetHashCode(), "Book.Title: stable hash across accesses");
        AssertTrue(ProtocolBag_BookConsumer.SamePath(book, repeatedBook), "Book.Title: Swift agrees the paths are equal");

        global::Swift.AnyKeyPath bookPath = book;
        global::Swift.AnyKeyPath moviePath = movie;
        AssertFalse(bookPath.Equals(moviePath), "Book.Title and Movie.Title: different protocol roots compare unequal");
    }
}
