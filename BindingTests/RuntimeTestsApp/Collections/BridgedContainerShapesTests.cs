// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System.Diagnostics;
using Foundation;
using RuntimeTestsApp.Infrastructure;
using Swift;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Collections;

/// <summary>
/// Containers that cross to .NET as the Objective-C collections they bridge to, and the keys inside
/// them: a C# conformer Swift hands a container of URLs (as an argument, a property's new value or a
/// subscript index) and asks for one back; a dictionary keyed by a Swift class, pure Swift or
/// NSObject-rooted, beside a URL value; and String keys, which Swift compares by canonical
/// equivalence rather than by their UTF-16.
/// </summary>
public class BridgedContainerShapesTests : TestBase
{
    public BridgedContainerShapesTests(TestResults results) : base(results) { }

    static string Url(string name) => $"https://example.com/{name}";

    static string Url(nint position) => $"https://example.com/{position}";

    static NSUrl NSUrlOf(string name) => new(Url(name));

    static string Join(IEnumerable<NSUrl> urls) => string.Join(",", urls.Select(u => u.AbsoluteString));

    static string Names(IEnumerable<NSUrl> urls) => string.Join(",", urls.Select(u => u.LastPathComponent));

    // ── A conformer Swift hands containers of URLs ────────────────────────────────────────

    sealed class UrlSink : IURLContainerSink
    {
        // A URL the conformer puts in what it makes, when set, so a caller can watch its retain count.
        public NSUrl? Kept { get; set; }

        public IReadOnlyList<NSUrl> StoredURLs { get; set; } = Array.Empty<NSUrl>();

        public IReadOnlyDictionary<string, IReadOnlyList<NSUrl>> StoredGroups { get; set; } = new Dictionary<string, IReadOnlyList<NSUrl>>();

        public nint this[IEnumerable<NSUrl> count] => count.Count(u => u.AbsoluteString!.StartsWith("https://example.com/", StringComparison.Ordinal));

        public string DescribeArray(IEnumerable<NSUrl> urls) => Names(urls);

        public string DescribeSet(IReadOnlySet<NSUrl> urls)
            => Names(urls.OrderBy(u => u.AbsoluteString, StringComparer.Ordinal))
               + (urls.Contains(NSUrlOf("a")) ? "+a" : "-a")
               + (urls.Contains(NSUrlOf("c")) ? "+c" : "-c");

        public string DescribeIndex(IDictionary<string, NSUrl> urls)
            => string.Join(";", urls.OrderBy(e => e.Key, StringComparer.Ordinal).Select(e => $"{e.Key}={e.Value.LastPathComponent}"))
               + (urls.TryGetValue("b", out var b) ? $"|b={b.LastPathComponent}" : "|no b");

        public string DescribeNames(IDictionary<NSUrl, string> names)
            => string.Join(";", names.Values.OrderBy(n => n, StringComparer.Ordinal))
               + (names.TryGetValue(NSUrlOf("b"), out var b) ? $"|{b}" : "|no b");

        public string DescribeOptionalArray(IReadOnlyList<NSUrl>? urls) => urls is null ? "nil" : Names(urls);

        public string DescribeGroups(IDictionary<string, IEnumerable<NSUrl>> groups)
            => string.Join(";", groups.OrderBy(e => e.Key, StringComparer.Ordinal).Select(e => $"{e.Key}:{Names(e.Value)}"));

        public string DescribeRows(IEnumerable<IEnumerable<NSUrl>> rows) => string.Join("|", rows.Select(Names));

        public string DescribeTagged(IEnumerable<NSUrl> urls, string urlsNS, NSUrl url, nint urlNS, nint urlsBridged)
            => $"{Names(urls)}|{urlsNS}|{url.LastPathComponent}|{urlNS}|{urlsBridged}";

        public IReadOnlyDictionary<string, IReadOnlyList<NSUrl>> MakeGroups()
            => new Dictionary<string, IReadOnlyList<NSUrl>>
            {
                ["x"] = new[] { NSUrlOf("a") },
                ["yz"] = new[] { NSUrlOf("b"), NSUrlOf("c") },
            };

        public IReadOnlyList<NSUrl>? MakeOptionalArray(bool present) => present ? new[] { Kept ?? NSUrlOf("a"), NSUrlOf("c") } : null;
    }

    public void TestConformerStoresURLContainersForSwift()
    {
        var sink = new UrlSink();
        AssertEqual("ab:a,b;c:c", TestLibFunctions.UrlSinkStoreAndReadGroups(sink), "nested dictionary property: Swift reads the groups it set");
        AssertEqual($"{Url("c")},{Url("a")}", TestLibFunctions.UrlSinkStoreAndRead(sink), "array property: Swift reads the URLs it set");
        AssertEqual("c,a", Names(sink.StoredURLs), "array property: the conformer holds the URLs");
        AssertEqual($"x:{Url("a")};yz:{Url("b")},{Url("c")}", TestLibFunctions.UrlSinkReadGroups(sink), "nested dictionary return: each group produced by the conformer");
        AssertEqual($"{Url("a")},{Url("c")}", TestLibFunctions.UrlSinkReadOptionalArray(sink, true), "optional array return: present");
        AssertEqual("nil", TestLibFunctions.UrlSinkReadOptionalArray(sink, false), "optional array return: nil");
    }

    public void TestAConformerReadsEachArgumentBesideSiblingsNamedLikeTheBridgedLocals()
        => AssertEqual("a,b|tag|c|7|9", TestLibFunctions.UrlSinkDescribeTagged(new UrlSink()), "every argument as Swift passed it");

    public void TestConformerReadsURLContainers()
    {
        var sink = new UrlSink();
        AssertEqual("a,b", TestLibFunctions.UrlSinkDescribeArray(sink), "array argument: both URLs in order");
        AssertEqual("a,b+a-c", TestLibFunctions.UrlSinkDescribeSet(sink), "set argument: both URLs and lookup by a fresh URL");
        AssertEqual("a=a;b=b|b=b", TestLibFunctions.UrlSinkDescribeIndex(sink), "URL-valued dictionary: entries and key lookup");
        AssertEqual("a;b|b", TestLibFunctions.UrlSinkDescribeNames(sink), "URL-keyed dictionary: entries and lookup by a fresh key");
        AssertEqual("c", TestLibFunctions.UrlSinkDescribeOptionalArray(sink, true), "optional array argument: present");
        AssertEqual("nil", TestLibFunctions.UrlSinkDescribeOptionalArray(sink, false), "optional array argument: nil");
        AssertEqual("ab:a,b;c:c", TestLibFunctions.UrlSinkDescribeGroups(sink), "dictionary of arrays: every group and URL");
        AssertEqual("a|b,c", TestLibFunctions.UrlSinkDescribeRows(sink), "array of arrays: every row and URL");
        AssertEqual((nint)3, TestLibFunctions.UrlSinkCount(sink), "array subscript: every URL in the index");
    }

    /// <summary>
    /// Handing a conformer bridged containers leaves a URL the conformer keeps where it was, as one
    /// explicit retain moves it by exactly one (the control): the receiver adopts the collection
    /// Swift hands over at +1 and releases nothing it does not own.
    /// </summary>
    public void TestHandingAConformerBridgedContainersKeepsAKeptURLsRetainCount()
    {
        var sink = new UrlSink();
        TestLibFunctions.UrlSinkStoreAndRead(sink);
        var kept = sink.StoredURLs[0];
        nuint baseline = kept.RetainCount;

        kept.DangerousRetain();
        AssertEqual(baseline + 1, kept.RetainCount, "control: one retain adds one reference");
        kept.DangerousRelease();
        AssertEqual(baseline, kept.RetainCount, "control: releasing it takes that reference back");

        for (int i = 0; i < 25; i++)
        {
            using (new NSAutoreleasePool())
            {
                AssertEqual("a,b", TestLibFunctions.UrlSinkDescribeArray(sink), "the conformer reads the array");
                AssertEqual("a=a;b=b|b=b", TestLibFunctions.UrlSinkDescribeIndex(sink), "and the dictionary");
            }
        }
        AssertEqual(baseline, kept.RetainCount, "25 crossings leave the kept URL's retain count where it was");
    }

    /// <summary>
    /// A conformer's array goes back to Swift as an NSArray built for the call, which the binding
    /// releases once Swift holds its own reference: a URL the conformer keeps returns to its retain
    /// count after every crossing, as one explicit retain moves it by exactly one (the control). A
    /// wrapper left to the finalizer instead holds the array, and the URL in it, until a collection runs.
    /// </summary>
    public void TestAContainerAConformerMakesLeavesAKeptURLsRetainCount()
    {
        var kept = NSUrlOf("a");
        var sink = new UrlSink { Kept = kept };
        nuint baseline = kept.RetainCount;

        kept.DangerousRetain();
        AssertEqual(baseline + 1, kept.RetainCount, "control: one retain adds one reference");
        kept.DangerousRelease();
        AssertEqual(baseline, kept.RetainCount, "control: releasing it takes that reference back");

        for (int i = 0; i < 25; i++)
        {
            using (new NSAutoreleasePool())
            {
                AssertEqual($"{Url("a")},{Url("c")}", TestLibFunctions.UrlSinkReadOptionalArray(sink, true), "Swift reads the optional array");
            }
        }
        AssertEqual(baseline, kept.RetainCount, "25 crossings leave the kept URL's retain count where it was");
    }

    // ── Native-only containers inside a bridged one ───────────────────────────────────────

    static string Counts(IEnumerable<KeyValuePair<NSUrl, IEnumerable<nint>>> groups)
        => string.Join(";", groups.Select(e => $"{e.Key.LastPathComponent}:{string.Join(",", e.Value)}").OrderBy(n => n, StringComparer.Ordinal));

    static string Rows(IEnumerable<IEnumerable<NSUrl>> rows)
        => string.Join("|", rows.Select(Names).OrderBy(n => n, StringComparer.Ordinal));

    public void TestURLKeyedCountGroupsRoundTrip()
    {
        var groups = TestLibFunctions.GetUrlCountGroups();
        AssertEqual(2, groups.Count, "Swift-created count groups: both entries return");
        AssertTrue(groups.TryGetValue(NSUrlOf("a"), out var a) && a.SequenceEqual(new nint[] { 1, 2 }),
            "Swift-created count groups: a fresh URL finds the counts in order");
        AssertEqual("3", string.Join(",", groups[NSUrlOf("b")]), "Swift-created count groups: the second URL's counts");
        AssertEqual("a:1,2;b:3", TestLibFunctions.UrlCountGroupsDescribe(groups.ToDictionary(e => e.Key, e => (IEnumerable<nint>)e.Value)),
            "Swift-created count groups: pass the same returned groups back to Swift");

        var built = new Dictionary<NSUrl, IEnumerable<nint>> { [NSUrlOf("a")] = new nint[] { 1, 2 }, [NSUrlOf("b")] = new nint[] { 3 } };
        AssertEqual("a:1,2;b:3", TestLibFunctions.UrlCountGroupsDescribe(built), "managed-created count groups: Swift reads every count");
    }

    public void TestCSharpReadsArraysOfOptionalIntsInADictionaryKeyedByURLs()
    {
        var groups = TestLibFunctions.GetUrlOptionalCountGroups();
        AssertTrue(groups.TryGetValue(NSUrlOf("a"), out var a) && a.SequenceEqual(new nint?[] { 1, null }), "the nil count comes back as null, in its place");
        var built = new Dictionary<NSUrl, IEnumerable<nint?>> { [NSUrlOf("a")] = new nint?[] { 1, null } };
        AssertEqual("a:1,nil", TestLibFunctions.UrlOptionalCountGroupsDescribe(built), "and a null C# count reaches Swift as nil");
    }

    public void TestURLKeyedTalliesRoundTrip()
    {
        var tallies = TestLibFunctions.GetUrlTallies();
        AssertTrue(tallies.TryGetValue(NSUrlOf("a"), out var a), "Swift-created tallies: lookup by a fresh URL");
        AssertEqual(2, a!.Count, "Swift-created tallies: both entries return");
        AssertTrue(a.TryGetValue("x", out var x) && x == 1 && a["y"] == 2, "Swift-created tallies: each value is under its own key");

        var built = new Dictionary<NSUrl, IDictionary<string, nint>> { [NSUrlOf("a")] = new Dictionary<string, nint> { ["x"] = 1, ["y"] = 2 } };
        AssertEqual("a:x=1,y=2", TestLibFunctions.UrlTalliesDescribe(built), "managed-created tallies: Swift reads every entry");
    }

    public void TestURLRowSetRoundTripsAndUsesOrderedEquality()
    {
        var rows = TestLibFunctions.GetUrlRowSet();
        AssertEqual(2, rows.Count, "Swift-created URL row set: both rows return");
        AssertEqual("a,b|c", Rows(rows), "Swift-created URL row set: every URL in order");
        AssertTrue(rows.Contains(new[] { NSUrlOf("a"), NSUrlOf("b") }), "URL row set equality: a fresh equal row is present");
        AssertFalse(rows.Contains(new[] { NSUrlOf("b"), NSUrlOf("a") }), "URL row set equality: a reordered row is different");
        AssertFalse(rows.Contains(new[] { NSUrlOf("a") }), "URL row set equality: a shorter row is different");
        AssertTrue(TestLibFunctions.UrlRowSetContains(rows.Select(r => (IEnumerable<NSUrl>)r).ToHashSet(), new[] { NSUrlOf("c") }),
            "Swift-created URL row set: Swift agrees on membership after the round trip");

        var built = new HashSet<IEnumerable<NSUrl>> { new[] { NSUrlOf("a"), NSUrlOf("b") }, new[] { NSUrlOf("c") } };
        AssertEqual("a,b|c", TestLibFunctions.UrlRowSetDescribe(built), "managed-created URL row set: Swift reads every row in order");
    }

    // ── Swift objects inside a bridged container ──────────────────────────────────────────

    static string Boxes(IEnumerable<KeyValuePair<NSUrl, URLValueBox>> index)
        => string.Join(";", index.Select(e => $"{e.Key.LastPathComponent}={e.Value.Name}").OrderBy(n => n, StringComparer.Ordinal));

    static string BoxRows(IEnumerable<KeyValuePair<NSUrl, IReadOnlyList<URLValueBox>>> rows)
        => string.Join(";", rows.Select(e => $"{e.Key.LastPathComponent}:{string.Join(",", e.Value.Select(b => b.Name))}").OrderBy(n => n, StringComparer.Ordinal));

    public void TestURLKeyedSwiftObjectsRoundTrip()
    {
        var index = TestLibFunctions.GetUrlBoxIndex();
        AssertEqual("a=x;b=y", Boxes(index), "Swift-created object dictionary: every object returns under its URL");
        AssertTrue(index.TryGetValue(NSUrlOf("a"), out var a) && a.Name == "x", "Swift-created object dictionary: a fresh URL finds its object");
        AssertEqual("a=x;b=y", TestLibFunctions.UrlBoxIndexDescribe(index.ToDictionary(e => e.Key, e => e.Value)),
            "Swift-created object dictionary: Swift reads the same returned objects after pass-back");

        using var x = new URLValueBox("x");
        using var y = new URLValueBox("y");
        var built = new Dictionary<NSUrl, URLValueBox> { [NSUrlOf("a")] = x, [NSUrlOf("b")] = y };
        AssertEqual("a=x;b=y", TestLibFunctions.UrlBoxIndexDescribe(built), "managed-created object dictionary: Swift reads every entry");
    }

    public void TestURLKeyedSwiftObjectRowsRoundTrip()
    {
        var rows = TestLibFunctions.GetUrlBoxRows();
        AssertEqual("a:x,y;b:", BoxRows(rows), "Swift-created object rows: ordered objects and empty row return");
        AssertEqual("a:x,y;b:", TestLibFunctions.UrlBoxRowsDescribe(rows.ToDictionary(e => e.Key, e => (IEnumerable<URLValueBox>)e.Value)),
            "Swift-created object rows: Swift reads the same returned rows after pass-back");

        using var x = new URLValueBox("x");
        using var y = new URLValueBox("y");
        var built = new Dictionary<NSUrl, IEnumerable<URLValueBox>> { [NSUrlOf("a")] = new[] { x, y }, [NSUrlOf("b")] = Array.Empty<URLValueBox>() };
        AssertEqual("a:x,y;b:", TestLibFunctions.UrlBoxRowsDescribe(built), "managed-created object rows: Swift reads both rows");
    }

    static readonly DateTimeOffset ReferenceDate = new(2001, 1, 1, 0, 0, 0, TimeSpan.Zero);

    static string Dates(IReadOnlyDictionary<NSUrl, DateTimeOffset> dates)
        => string.Join(";", dates.Select(e => $"{e.Key.LastPathComponent}={(e.Value - ReferenceDate).TotalSeconds:0.0###}").OrderBy(s => s, StringComparer.Ordinal));

    public void TestURLKeyedDatesRoundTrip()
    {
        var dates = TestLibFunctions.GetUrlDateIndex();
        AssertEqual("a=1000.0;b=-2.5", Dates(dates), "Swift-created date dictionary: each instant returns under its URL");
        AssertTrue(dates.TryGetValue(NSUrlOf("b"), out var b) && b == ReferenceDate.AddSeconds(-2.5),
            "Swift-created date dictionary: a fresh URL finds the same instant");
        AssertEqual("a=1000.0;b=-2.5", TestLibFunctions.UrlDateIndexDescribe(new Dictionary<NSUrl, DateTimeOffset>(dates)),
            "Swift-created date dictionary: Swift reads the same returned instants after pass-back");

        var built = new Dictionary<NSUrl, DateTimeOffset> { [NSUrlOf("a")] = ReferenceDate.AddSeconds(1000), [NSUrlOf("b")] = ReferenceDate.AddSeconds(-2.5) };
        AssertEqual("a=1000.0;b=-2.5", TestLibFunctions.UrlDateIndexDescribe(built), "managed-created date dictionary: Swift reads each instant");
        using var holder = new URLDateHolder();
        holder.Dates = built;
        AssertEqual("a=1000.0;b=-2.5", holder.GetDescribe(), "date dictionary property: Swift sees the assigned instants");
        AssertEqual("a=1000.0;b=-2.5", Dates(holder.Dates), "date dictionary property: the getter returns the assigned instants");
    }

    /// <summary>
    /// Swift objects C# puts in a bridged dictionary, with no other owner, are read by Swift after a
    /// collector has run beside the call.
    /// </summary>
    public void TestSwiftObjectsInABridgedDictionarySurviveACollectorRunningBeside()
    {
        RunBridgedContainerBatchWithGCPressure(() =>
        {
            // The shorter batch can finish before two collections complete.
            for (int i = 0; i < 200; i++)
            {
                using var pool = new NSAutoreleasePool();
                var index = new Dictionary<NSUrl, URLValueBox> { [NSUrlOf("a")] = new URLValueBox($"x{i}") };
                AssertEqual($"a=x{i}", TestLibFunctions.UrlBoxIndexDescribe(index),
                    $"Bridged object dictionary, iteration {i}: Swift reads the stored object");

                var rows = new Dictionary<NSUrl, IEnumerable<URLValueBox>>
                {
                    [NSUrlOf("a")] = new[] { new URLValueBox($"x{i}"), new URLValueBox($"y{i}") },
                };
                AssertEqual($"a:x{i},y{i}", TestLibFunctions.UrlBoxRowsDescribe(rows),
                    $"Bridged object rows, iteration {i}: Swift reads both stored objects");
            }
        });
    }

    // ── Sets of collections ───────────────────────────────────────────────────────────────

    public void TestASetOfSetsOfURLsFindsAFreshEqualGroup()
    {
        var groups = TestLibFunctions.GetUrlGroupSet();
        AssertEqual(2, groups.Count, "both groups come back");
        AssertTrue(groups.Contains(new HashSet<NSUrl> { NSUrlOf("b"), NSUrlOf("a") }), "a fresh group with the same URLs, in any order, is in the set");
        AssertTrue(groups.Contains(new HashSet<NSUrl> { NSUrlOf("c") }), "and so is the other one");
        AssertFalse(groups.Contains(new HashSet<NSUrl> { NSUrlOf("a") }), "a smaller group is another group");
    }

    // ── Dictionaries C# hands Swift, enumerated once ──────────────────────────────────────

    /// <summary>
    /// A dictionary whose every enumeration starts one entry later than the one before: a writer
    /// that reads its keys and values in separate passes pairs each key with another key's value.
    /// </summary>
    sealed class ShiftingIndex : Dictionary<string, NSUrl>, IEnumerable<KeyValuePair<string, NSUrl>>
    {
        int _passes;

        public ShiftingIndex(params string[] names)
        {
            foreach (var name in names)
                this[name] = NSUrlOf(name);
        }

        IEnumerator<KeyValuePair<string, NSUrl>> IEnumerable<KeyValuePair<string, NSUrl>>.GetEnumerator()
        {
            var entries = new List<KeyValuePair<string, NSUrl>>();
            foreach (var entry in (Dictionary<string, NSUrl>)this)
                entries.Add(entry);
            var shift = entries.Count == 0 ? 0 : _passes++ % entries.Count;
            return entries.Skip(shift).Concat(entries.Take(shift)).GetEnumerator();
        }
    }

    sealed class IndexSource : IURLIndexSource
    {
        public IReadOnlyDictionary<string, NSUrl> MakeIndex() => new ShiftingIndex("a", "b", "c");
    }

    public void TestSwiftReadsEachKeyWithItsOwnURL()
    {
        AssertEqual("a=a;b=b;c=c", TestLibFunctions.UrlIndexDescribe(new ShiftingIndex("a", "b", "c")), "an argument");
        AssertEqual("a=a;b=b;c=c|x=x;y=y", TestLibFunctions.UrlIndexRowsDescribe(new IDictionary<string, NSUrl>[] { new ShiftingIndex("a", "b", "c"), new ShiftingIndex("x", "y") }), "a dictionary in an array");
        using var holder = new URLIndexHolder();
        holder.Index = new ShiftingIndex("a", "b", "c");
        AssertEqual("a=a;b=b;c=c", holder.GetDescribe(), "a property's new value");
        holder[(nint)0] = new ShiftingIndex("p", "q", "r");
        AssertEqual("p=p;q=q;r=r", holder.GetDescribe(), "a subscript's new value");
        AssertEqual("a=a;b=b;c=c", TestLibFunctions.UrlIndexSourceDescribe(new IndexSource()), "a dictionary a conformer makes");
    }

    public void TestASubscriptSetterReadsAnIndexNamedLikeItsLocals()
    {
        using var holder = new URLIndexHolder();
        holder[(nint)0] = new Dictionary<string, NSUrl> { ["k"] = NSUrlOf("v") };
        AssertEqual("k=v", holder.GetDescribe(), "the Int index named __val reaches Swift beside the new value");
        AssertEqual("k=v", string.Join(";", holder[(nint)0].Select(e => $"{e.Key}={e.Value.LastPathComponent}")), "and reads back");
        AssertEqual(0, holder[(nint)1].Count, "another index reads Swift's empty dictionary");
        holder["urls"] = new[] { NSUrlOf("a"), NSUrlOf("b") };
        AssertEqual("a,b", holder.GetDescribeURLs(), "the String index named __val reaches Swift beside the new value");
        AssertEqual("a,b", Names(holder["urls"]!), "and reads back");
        holder["other"] = new[] { NSUrlOf("c") };
        AssertEqual("a,b", holder.GetDescribeURLs(), "another key leaves the URLs as they were");
        holder["urls"] = null;
        AssertEqual("nil", holder.GetDescribeURLs(), "a null new value reaches Swift as nil");
    }

    sealed class NestedSink : INestedNativeContainerSink
    {
        public string DescribeCounts(IDictionary<NSUrl, IEnumerable<nint>> counts) => Counts(counts);

        public string DescribeRowSet(IReadOnlySet<IEnumerable<NSUrl>> rows) => Rows(rows);

        public IReadOnlyDictionary<NSUrl, IReadOnlyList<nint>> MakeCounts()
            => new Dictionary<NSUrl, IReadOnlyList<nint>> { [NSUrlOf("x")] = new nint[] { 4, 5 }, [NSUrlOf("y")] = Array.Empty<nint>() };

        public IReadOnlySet<IReadOnlyList<NSUrl>> MakeRowSet()
            => new HashSet<IReadOnlyList<NSUrl>> { new[] { NSUrlOf("p"), NSUrlOf("q") }, new[] { NSUrlOf("r") } };

        public string DescribeSelfNamed(IEnumerable<NSUrl> urls, nint selfProto) => $"{Names(urls)}|{selfProto}";
    }

    public void TestConformerReadsAndReturnsNestedNativeContainers()
    {
        var sink = new NestedSink();
        AssertEqual("a:1,2;b:3", TestLibFunctions.NestedSinkDescribeCounts(sink), "nested count dictionary argument: every count");
        AssertEqual("a,b|c", TestLibFunctions.NestedSinkDescribeRowSet(sink), "nested row set argument: every row");
        AssertEqual("x:4,5;y:", TestLibFunctions.NestedSinkReadCounts(sink), "nested count dictionary return: counts and empty entry");
        AssertEqual("p,q|r", TestLibFunctions.NestedSinkReadRowSet(sink), "nested row set return: every row");
    }

    public void TestAConformerReadsAnArgumentNamedLikeTheThunksOwnLocal()
        => AssertEqual("a|41", TestLibFunctions.NestedSinkDescribeSelfNamed(new NestedSink()), "the argument Swift passed, not the conformer");

    // ── Optional bridged containers C# sets ───────────────────────────────────────────────

    static void SetEveryContainer(OptionalBridgedContainerHolder holder, NSUrl url, SwiftKeyNode node)
    {
        holder.Urls = new[] { url };
        holder.UrlSet = new HashSet<NSUrl> { url };
        holder.Index = new Dictionary<string, NSUrl> { ["k"] = url };
        holder.NodeIndex = new Dictionary<SwiftKeyNode, NSUrl> { [node] = url };
    }

    static void ClearEveryContainer(OptionalBridgedContainerHolder holder)
    {
        holder.Urls = null;
        holder.UrlSet = null;
        holder.Index = null;
        holder.NodeIndex = null;
    }

    public void TestSwiftReadsOptionalBridgedContainersCSharpSets()
    {
        using var holder = new OptionalBridgedContainerHolder();
        using var node = new SwiftKeyNode("n");
        AssertEqual("nil|nil|nil|nil", holder.GetDescribe(), "every container starts nil");
        SetEveryContainer(holder, NSUrlOf("a"), node);
        AssertEqual("a|a|k=a|n=a", holder.GetDescribe(), "every container Swift stored");
        ClearEveryContainer(holder);
        AssertEqual("nil|nil|nil|nil", holder.GetDescribe(), "and nil again");
    }

    /// <summary>
    /// Setting an optional bridged container builds the collection Swift stores, which the setter
    /// releases once Swift holds its own copy: after the containers are set and cleared, the URL and
    /// the node key in them are back at their retain counts, as one explicit retain moves each by
    /// exactly one (the control). A collection whose handle is read off a temporary wrapper is left
    /// to that wrapper's finalizer, holding every element until a collection runs.
    /// </summary>
    public void TestSettingOptionalBridgedContainersLeavesTheirElementsRetainCounts()
    {
        using var holder = new OptionalBridgedContainerHolder();
        using var node = new SwiftKeyNode("n");
        var url = NSUrlOf("a");
        nuint baseline = url.RetainCount;
        nint nodeBaseline = TestLibFunctions.SwiftKeyNodeRetainCount(node);

        url.DangerousRetain();
        AssertEqual(baseline + 1, url.RetainCount, "control: one retain adds one reference");
        url.DangerousRelease();
        AssertEqual(baseline, url.RetainCount, "control: releasing it takes that reference back");
        using (var control = new SwiftKeyNodeArrayStore())
        {
            control.Keep(new[] { node });
            AssertEqual(nodeBaseline + 1, TestLibFunctions.SwiftKeyNodeRetainCount(node), "control: the array Swift keeps holds one reference");
            control.Clear();
            AssertEqual(nodeBaseline, TestLibFunctions.SwiftKeyNodeRetainCount(node), "control: clearing it releases that reference");
        }

        for (int i = 0; i < 25; i++)
        {
            using (new NSAutoreleasePool())
            {
                SetEveryContainer(holder, url, node);
                AssertEqual("a|a|k=a|n=a", holder.GetDescribe(), "Swift stored every container");
                ClearEveryContainer(holder);
            }
        }
        AssertEqual(baseline, url.RetainCount, "25 sets leave the URL's retain count where it was");
        AssertEqual(nodeBaseline, TestLibFunctions.SwiftKeyNodeRetainCount(node), "and the node key's");
    }

    /// <summary>
    /// The collections a setter builds are read while a collector runs beside it, on a background
    /// thread: every value Swift stores is the one C# set.
    /// </summary>
    public void TestOptionalBridgedContainersSurviveACollectorRunningBeside()
    {
        RunBridgedContainerBatchWithGCPressure(() =>
        {
            using var holder = new OptionalBridgedContainerHolder();
            for (int i = 0; i < 200; i++)
            {
                using (new NSAutoreleasePool())
                {
                    var name = $"u{i}";
                    holder.Urls = new[] { NSUrlOf(name) };
                    holder.UrlSet = new HashSet<NSUrl> { NSUrlOf(name) };
                    holder.Index = new Dictionary<string, NSUrl> { ["k"] = NSUrlOf(name) };
                    holder.NodeIndex = new Dictionary<SwiftKeyNode, NSUrl> { [new SwiftKeyNode("n")] = NSUrlOf(name) };
                    AssertEqual($"{name}|{name}|k={name}|n={name}", holder.GetDescribe(),
                        $"optional bridged container iteration {i}");
                }
            }
        });
    }

    private void RunBridgedContainerBatchWithGCPressure(Action workload)
    {
        Task.Run(() => RunWithConcurrentGCPressure(workload,
            collectionIntervalMs: 1, minimumOverlappingCollections: 2)).GetAwaiter().GetResult();
    }

    // ── A Swift class key beside a bridged value ──────────────────────────────────────────

    static Dictionary<SwiftKeyNode, NSUrl> NodeIndex(params string[] names)
    {
        var result = new Dictionary<SwiftKeyNode, NSUrl>();
        for (int i = 0; i < names.Length; i++)
            result[new SwiftKeyNode(names[i])] = new NSUrl(Url(i));
        return result;
    }

    public void TestSwiftClassKeyedURLDictionaryCrossesBothWays()
    {
        {
            var index = TestLibFunctions.SwiftKeyNodeURLIndex(new[] { "a", "b" });
            AssertEqual(2, index.Count, "Swift-created Swift-key dictionary: every entry comes back");
            AssertEqual("a,b", string.Join(",", index.Keys.Select(k => k.Name).OrderBy(n => n, StringComparer.Ordinal)), "Swift-created Swift-key dictionary: keyed by the nodes Swift made");
            AssertTrue(index.TryGetValue(new SwiftKeyNode("b"), out var b) && b.AbsoluteString == Url(1), "Swift-created Swift-key dictionary: a fresh, equal node finds its URL");
            AssertFalse(index.ContainsKey(new SwiftKeyNode("c")), "Swift-created Swift-key dictionary: an absent node is not found");
        }

        {
            var index = NodeIndex("a", "b");
            AssertEqual(Url(0), TestLibFunctions.SwiftKeyNodeURLLookUp(index, "a"), "managed-created Swift-key dictionary: Swift finds a node it made itself");
            AssertEqual(Url(1), TestLibFunctions.SwiftKeyNodeURLLookUp(index, "b"), "managed-created Swift-key dictionary: and the other one");
            AssertEqual(null, TestLibFunctions.SwiftKeyNodeURLLookUp(index, "c"), "managed-created Swift-key dictionary: and misses an absent one");
        }

        {
            var holder = new SwiftKeyNodeURLHolder();
            holder.Index = NodeIndex("a", "b");
            AssertEqual(Url(1), holder.Url("b"), "Swift-key dictionary property: Swift finds a node C# set with one it made itself");
            AssertEqual(null, holder.Url("c"), "Swift-key dictionary property: and misses an absent one");
            AssertTrue(holder.Index.TryGetValue(new SwiftKeyNode("a"), out var a) && a.AbsoluteString == Url(0), "Swift-key dictionary property: the property reads back");
        }
    }

    public void TestNestedSwiftClassKeyedURLDictionaries()
    {
        {
            var nested = TestLibFunctions.SwiftKeyNodeNestedURLIndex("g", new[] { "a", "b" });
            AssertTrue(nested.TryGetValue(new SwiftKeyNode("g"), out var inner), "Swift-created nested Swift-key dictionary: a fresh, equal node finds the inner dictionary");
            AssertTrue(inner!.TryGetValue(new SwiftKeyNode("b"), out var b) && b.AbsoluteString == Url(1), "Swift-created nested Swift-key dictionary: and its URL");
        }

        {
            var index = new Dictionary<SwiftKeyNode, IDictionary<SwiftKeyNode, NSUrl>> { [new SwiftKeyNode("g")] = NodeIndex("a", "b") };
            AssertEqual(Url(1), TestLibFunctions.SwiftKeyNodeNestedURLLookUp(index, "g", "b"), "managed-created nested Swift-key dictionary: Swift finds both nodes");
            AssertEqual(null, TestLibFunctions.SwiftKeyNodeNestedURLLookUp(index, "h", "b"), "managed-created nested Swift-key dictionary: and misses an absent outer node");
        }

        {
            var list = TestLibFunctions.SwiftKeyNodeURLIndexList(new[] { "a", "b" });
            AssertEqual(2, list.Count, "Swift-key dictionary array: one dictionary per name");
            AssertTrue(list[1].TryGetValue(new SwiftKeyNode("b"), out var b) && b.AbsoluteString == Url(1), "Swift-key dictionary array: a fresh, equal node finds its URL");
            AssertFalse(list[1].ContainsKey(new SwiftKeyNode("a")), "Swift-key dictionary array: a node of another dictionary is not found");
        }
    }

    public void TestCSharpReadsAnOptionalDictionaryKeyedBySwiftClass()
    {
        AssertTrue(TestLibFunctions.SwiftKeyNodeURLIndexOrNil(null) is null, "nil reads back as null");
        var index = TestLibFunctions.SwiftKeyNodeURLIndexOrNil(new[] { "a" });
        AssertTrue(index is not null && index.TryGetValue(new SwiftKeyNode("a"), out var a) && a.AbsoluteString == Url(0), "a dictionary reads back");
    }

    sealed class NodeSink : ISwiftKeyNodeURLSink
    {
        public string Url(IDictionary<SwiftKeyNode, NSUrl> index, string name)
            => index.TryGetValue(new SwiftKeyNode(name), out var url) ? $"{index.Count}:{url.AbsoluteString}" : $"{index.Count}:missing";
    }

    public void TestAConformerReadsADictionaryKeyedBySwiftClass()
    {
        var sink = new NodeSink();
        AssertEqual($"2:{Url(1)}", TestLibFunctions.SwiftKeyNodeAskURLSink(sink, new[] { "a", "b" }, "b"), "the conformer finds a fresh, equal node");
        AssertEqual("2:missing", TestLibFunctions.SwiftKeyNodeAskURLSink(sink, new[] { "a", "b" }, "c"), "and misses an absent one");
    }

    /// <summary>
    /// Handing Swift a dictionary keyed by a Swift class leaves the key's retain count where it was,
    /// as an array Swift keeps adds exactly one reference (the control).
    /// </summary>
    public void TestCrossingADictionaryKeyedBySwiftClassKeepsTheKeysRetainCount()
    {
        using var node = new SwiftKeyNode("a");
        nint baseline = TestLibFunctions.SwiftKeyNodeRetainCount(node);

        using (var control = new SwiftKeyNodeArrayStore())
        {
            control.Keep(new[] { node });
            AssertEqual(baseline + 1, TestLibFunctions.SwiftKeyNodeRetainCount(node), "control: the array Swift keeps holds one reference");
            control.Clear();
            AssertEqual(baseline, TestLibFunctions.SwiftKeyNodeRetainCount(node), "control: clearing it releases that reference");
        }

        var index = new Dictionary<SwiftKeyNode, NSUrl> { [node] = new NSUrl(Url(0)) };
        for (int i = 0; i < 25; i++)
        {
            using (new NSAutoreleasePool())
                AssertEqual(Url(0), TestLibFunctions.SwiftKeyNodeURLLookUp(index, "a"), "Swift finds the node");
        }
        AssertEqual(baseline, TestLibFunctions.SwiftKeyNodeRetainCount(node), "25 crossings leave the node's retain count where it was");
    }

    // ── An NSObject-rooted Swift class key beside a bridged value ──────────────────────────

    public void TestRootedSwiftClassKeyedURLDictionaries()
    {
        {
            var index = TestLibFunctions.SwiftKeyRootedNodeURLIndex(new[] { "a", "b" });
            AssertEqual(2, index.Count, "Swift-created ObjC-rooted key dictionary: every entry comes back");
            AssertTrue(index.TryGetValue(new SwiftKeyRootedNode("b"), out var b) && b.AbsoluteString == Url(1), "Swift-created ObjC-rooted key dictionary: a fresh, equal node finds its URL");
            AssertFalse(index.ContainsKey(new SwiftKeyRootedNode("c")), "Swift-created ObjC-rooted key dictionary: an absent node is not found");
        }

        {
            var index = new Dictionary<SwiftKeyRootedNode, NSUrl>
            {
                [new SwiftKeyRootedNode("a")] = new NSUrl(Url(0)),
                [new SwiftKeyRootedNode("b")] = new NSUrl(Url(1)),
            };
            AssertEqual(Url(0), TestLibFunctions.SwiftKeyRootedNodeURLLookUp(index, "a"), "managed-created ObjC-rooted key dictionary: Swift finds a node it made itself");
            AssertEqual(Url(1), TestLibFunctions.SwiftKeyRootedNodeURLLookUp(index, "b"), "managed-created ObjC-rooted key dictionary: and the other one");
            AssertEqual(null, TestLibFunctions.SwiftKeyRootedNodeURLLookUp(index, "c"), "managed-created ObjC-rooted key dictionary: and misses an absent one");
        }

        {
            var list = TestLibFunctions.SwiftKeyRootedNodeURLIndexList(new[] { "a", "b" });
            AssertEqual(2, list.Count, "ObjC-rooted key dictionary array: one dictionary per name");
            AssertTrue(list[0].TryGetValue(new SwiftKeyRootedNode("a"), out var a) && a.AbsoluteString == Url(0), "ObjC-rooted key dictionary array: a fresh, equal node finds its URL");
            AssertFalse(list[0].ContainsKey(new SwiftKeyRootedNode("b")), "ObjC-rooted key dictionary array: a node of another dictionary is not found");
        }
    }

    /// <summary>
    /// Handing Swift a dictionary keyed by an NSObject-rooted Swift class leaves the key's retain
    /// count where it was, as one explicit retain moves it by exactly one (the control).
    /// </summary>
    public void TestCrossingADictionaryKeyedByARootedSwiftClassKeepsTheKeysRetainCount()
    {
        var node = new SwiftKeyRootedNode("a");
        var index = new Dictionary<SwiftKeyRootedNode, NSUrl> { [node] = new NSUrl(Url(0)) };
        nuint baseline = node.RetainCount;

        node.DangerousRetain();
        AssertEqual(baseline + 1, node.RetainCount, "control: one retain adds one reference");
        node.DangerousRelease();
        AssertEqual(baseline, node.RetainCount, "control: releasing it takes that reference back");

        for (int i = 0; i < 25; i++)
        {
            using (new NSAutoreleasePool())
                AssertEqual(Url(0), TestLibFunctions.SwiftKeyRootedNodeURLLookUp(index, "a"), "Swift finds the node");
        }
        AssertEqual(baseline, node.RetainCount, "25 crossings leave the node's retain count where it was");
    }

    // ── String keys compared as Swift compares them ─────────────────────────────────────────

    const string Precomposed = "été";      // "été", each é one scalar
    const string Decomposed = "été";     // "été", each é an e and a combining acute
    const string Kelvin = "K";                  // KELVIN SIGN, canonically "K"

    public void TestCanonicalStringKeysInNestedValueDictionaries()
    {
        {
            var list = TestLibFunctions.CanonicalStringIndexList(new[] { Precomposed, Kelvin, "plain" });
            AssertTrue(list[0].TryGetValue(Decomposed, out var first) && first == 0, "nested String-key dictionary: the decomposed spelling finds the precomposed key");
            AssertTrue(list[1].ContainsKey("K"), "nested String-key dictionary: an ASCII K finds the Kelvin sign");
            AssertTrue(list[2].ContainsKey("plain"), "nested String-key dictionary: an ASCII key finds itself");
            AssertFalse(list[0].ContainsKey("ete"), "nested String-key dictionary: a key without accents is another key");
            AssertFalse(list[2].ContainsKey("Plain"), "nested String-key dictionary: and so is another case");
        }

        {
            var list = TestLibFunctions.CanonicalOptionalStringIndexList(new[] { Precomposed, null });
            AssertTrue(list[0].TryGetValue(Decomposed, out var first) && first == 0, "nested optional String-key dictionary: the decomposed spelling finds the precomposed key");
            AssertTrue(list[1].TryGetValue(null, out var nil) && nil == 1, "nested optional String-key dictionary: the nil key is still found");
            AssertFalse(list[1].ContainsKey(Decomposed), "nested optional String-key dictionary: and holds no other key");
        }
    }

    public void TestCanonicalStringElementsInSets()
    {
        {
            var list = TestLibFunctions.CanonicalStringSetList(new[] { Precomposed, Kelvin });
            AssertEqual(2, list[0].Count, "nested String set: both elements come back");
            AssertTrue(list[0].Contains(Decomposed), "nested String set: the decomposed spelling is in the set");
            AssertTrue(list[0].Contains("K"), "nested String set: and so is an ASCII K");
            AssertFalse(list[0].Contains("k"), "nested String set: but not a lowercase k");
        }

        {
            var set = TestLibFunctions.CanonicalStringSet(new[] { Precomposed });
            AssertTrue(set.Contains(Decomposed), "standalone String set: the decomposed spelling is in the set");
        }
    }

    public void TestCanonicalStringKeysInBridgedURLDictionaries()
    {
        {
            var index = TestLibFunctions.CanonicalStringURLIndex(new[] { Precomposed, "plain" });
            AssertTrue(index.TryGetValue(Decomposed, out var url) && url.AbsoluteString == Url(0), "bridged String-key URL dictionary: the decomposed spelling finds its URL");
            AssertTrue(index.ContainsKey("plain"), "bridged String-key URL dictionary: an ASCII key finds itself");
        }

        {
            var groups = TestLibFunctions.CanonicalStringNestedURLIndex(new[] { "x", Precomposed }, new[] { Precomposed, "plain" });
            AssertTrue(groups.TryGetValue(Decomposed, out var group), "nested bridged String-key URL dictionary: the decomposed spelling finds the outer key");
            AssertTrue(group!.TryGetValue(Decomposed, out var url) && url.AbsoluteString == Url(0), "nested bridged String-key URL dictionary: and the inner one");
            AssertTrue(groups["x"].ContainsKey("plain"), "nested bridged String-key URL dictionary: an ASCII key finds itself");
        }
    }

    sealed class StringSink : ICanonicalStringSink
    {
        public nint Value(IDictionary<string, nint> index, string key) => index.TryGetValue(key, out var value) ? value : -1;
    }

    public void TestAConformerFindsACanonicallyEqualKey()
    {
        var sink = new StringSink();
        AssertEqual((nint)0, TestLibFunctions.CanonicalStringAskSink(sink, new[] { Precomposed, "x" }, Decomposed), "the decomposed spelling finds the precomposed key");
        AssertEqual((nint)1, TestLibFunctions.CanonicalStringAskSink(sink, new[] { Precomposed, "x" }, "x"), "an ASCII key finds itself");
        AssertEqual((nint)(-1), TestLibFunctions.CanonicalStringAskSink(sink, new[] { Precomposed }, "ete"), "a key without accents is another key");
    }

    /// <summary>
    /// The cost of comparing through Swift on a large nested copy: 200 dictionaries of 100 keys each,
    /// half of them non-ASCII. Every dictionary is read once, then every key is looked up, the
    /// non-ASCII ones by their decomposed spelling (so each of those lookups asks Swift's <c>==</c>),
    /// beside the same lookups in ordinal copies. Logged for the record; the assertions only check
    /// every key is found.
    /// </summary>
    public void TestALargeNestedStringKeyedCopyFindsEveryKey()
    {
        const int count = 200, width = 100;
        var list = TestLibFunctions.CanonicalStringLargeIndexList(count, width);
        string[][] Keys(string accented) => Enumerable.Range(0, count)
            .Select(row => Enumerable.Range(0, width)
                .Select(column => column % 2 == 0 ? $"key-{row}-{column}" : $"{accented}-{row}-{column}")
                .ToArray())
            .ToArray();
        var decomposedKeys = Keys("clé");
        var precomposedKeys = Keys("clé");

        // The list reads an element from Swift each time it is indexed: read each dictionary once.
        var read = Stopwatch.StartNew();
        var rows = list.ToList();
        read.Stop();

        var lookUp = Stopwatch.StartNew();
        int found = 0;
        for (int row = 0; row < count; row++)
            for (int column = 0; column < width; column++)
                if (rows[row].TryGetValue(decomposedKeys[row][column], out var value) && value == column)
                    found++;
        lookUp.Stop();

        var ordinalRows = rows.Select(index => index.ToDictionary(e => e.Key, e => e.Value, StringComparer.Ordinal)).ToList();
        var ordinalLookUp = Stopwatch.StartNew();
        int ordinalFound = 0;
        for (int row = 0; row < count; row++)
            for (int column = 0; column < width; column++)
                if (ordinalRows[row].TryGetValue(precomposedKeys[row][column], out var value) && value == column)
                    ordinalFound++;
        ordinalLookUp.Stop();

        Console.WriteLine($"[rcf3-perf] {count}x{width} String-keyed copy: read {read.Elapsed.TotalMilliseconds:F1} ms, " +
                          $"{count * width} lookups through Swift {lookUp.Elapsed.TotalMilliseconds:F1} ms (half by the decomposed spelling), " +
                          $"{count * width} ordinal lookups {ordinalLookUp.Elapsed.TotalMilliseconds:F1} ms");
        AssertEqual(count * width, found, "every key is found, the non-ASCII ones by their decomposed spelling");
        AssertEqual(count * width, ordinalFound, "every key is found in the ordinal copies by its own spelling");
    }
}
