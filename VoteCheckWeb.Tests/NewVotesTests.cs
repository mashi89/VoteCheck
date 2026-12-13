using System.Xml.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using VoteCheckWeb.Data;
using VoteCheckWeb.Feed;

namespace VoteCheckWeb.Tests;

// What a client polling for new votes is told: the cursor endpoint's count and the Atom
// feed. Both are the reason a widget or a feed reader can say "something is new", so the
// tests aim at the ways that judgement goes wrong. Ordering by identifier text,
// counting struck divisions, and treating an unknown cursor as "everything is new" are the
// three that would mislead a person rather than merely look odd.
[TestClass]
public class NewVotesTests {

    private static readonly XNamespace Atom = "http://www.w3.org/2005/Atom";

    private TestDb _db = null!;

    [TestInitialize]
    public void Setup() {
        _db = new TestDb();
        // Sitting 24 is in March and sitting 114 in November. As text, "2009-114-…" sorts
        // first, so a cursor compared on the identifier would count history backwards.
        _db.AddSession( "2009-24-1", "2009-03-13", "Ensimmäinen käsittely", "Opintotuki", 2009, 24, 1, yes: 2, no: 1 );
        _db.AddSession( "2009-114-4", "2009-11-27", "Toinen käsittely", "Tuloveroasteikko", 2009, 114, 4, yes: 1, no: 2 );
        _db.AddSession( "2009-114-5", "2009-11-27", "Hylkäysehdotus", "", 2009, 114, 5, yes: 3 );
        _db.AddSession( "2009-200-1", "2009-12-01", "Mitätöity", "Peruttu", 2009, 200, 1, cancelled: true );
        _db.AddSession( "2010-3-1", "2010-02-02", "Ainoa käsittely", "Vuoden ensimmäinen", 2010, 3, 1, yes: 4 );
    }

    [TestCleanup]
    public void Cleanup() => _db.Dispose();

    [TestMethod]
    public void After_CountsChronologically_NotByIdentifierText() {
        var after = _db.Queries.SessionsAfterId( "2009-24-1", 50 )!;

        Assert.AreEqual( 3, after.Total );
        CollectionAssert.AreEqual(
            new[] { "2010-3-1", "2009-114-5", "2009-114-4" },
            after.Sessions.Select( s => s.Id ).ToArray() );
    }

    [TestMethod]
    public void After_WithinOneSitting_UsesTheVoteNumber() {
        var after = _db.Queries.SessionsAfterId( "2009-114-4", 50 )!;

        CollectionAssert.AreEqual( new[] { "2010-3-1", "2009-114-5" }, after.Sessions.Select( s => s.Id ).ToArray() );
    }

    [TestMethod]
    public void After_LeavesOutAnnulledDivisions_ButAcceptsOneAsTheCursor() {
        // 2009-200-1 lies between the cursor and 2010-3-1 but is struck, so only one is new.
        Assert.AreEqual( 1, _db.Queries.SessionsAfterId( "2009-114-5", 50 )!.Total );

        var fromStruck = _db.Queries.SessionsAfterId( "2009-200-1", 50 )!;
        Assert.AreEqual( 1, fromStruck.Total );
        Assert.AreEqual( "2010-3-1", fromStruck.Sessions.Single().Id );
    }

    [TestMethod]
    public void After_TotalIsExact_WhenTheListIsCapped() {
        var after = _db.Queries.SessionsAfterId( "2009-24-1", 1 )!;

        Assert.AreEqual( 3, after.Total );
        Assert.AreEqual( "2010-3-1", after.Sessions.Single().Id );
    }

    [TestMethod]
    public void After_TheNewestDivision_HasNothingAfterIt() {
        var after = _db.Queries.SessionsAfterId( "2010-3-1", 50 )!;

        Assert.AreEqual( 0, after.Total );
        Assert.AreEqual( 0, after.Sessions.Count );
    }

    [TestMethod]
    public void After_AnUnknownCursor_IsNull_NotTheWholeArchive() {
        Assert.IsNull( _db.Queries.SessionsAfterId( "2099-1-1", 50 ) );
    }

    [TestMethod]
    public void Feed_HasOneEntryPerDivision_NewestFirst_KeyedByPermalink() {
        var xml = AtomFeed.Build( _db.Queries.LatestSessions( 50 ), "https://example.test" );
        var feed = XDocument.Parse( xml ).Root!;

        Assert.AreEqual( Atom + "feed", feed.Name );
        var ids = feed.Elements( Atom + "entry" ).Select( e => e.Element( Atom + "id" )!.Value ).ToArray();
        CollectionAssert.AreEqual( new[] {
            "https://example.test/vote/2010-3-1",
            "https://example.test/vote/2009-114-5",
            "https://example.test/vote/2009-114-4",
            "https://example.test/vote/2009-24-1",
        }, ids );
        Assert.AreEqual( "2010-02-02T00:00:00Z", feed.Element( Atom + "updated" )!.Value );
    }

    [TestMethod]
    public void Feed_HeadsAnEntryWithTheSubject_AndFallsBackToTheTitle() {
        var feed = XDocument.Parse( AtomFeed.Build( _db.Queries.LatestSessions( 50 ), "https://example.test" ) ).Root!;
        var entries = feed.Elements( Atom + "entry" ).ToDictionary(
            e => e.Element( Atom + "id" )!.Value.Split( '/' ).Last() );

        Assert.AreEqual( "Tuloveroasteikko", entries[ "2009-114-4" ].Element( Atom + "title" )!.Value );
        // Upstream left this one without a subject.
        Assert.AreEqual( "Hylkäysehdotus", entries[ "2009-114-5" ].Element( Atom + "title" )!.Value );
        StringAssert.StartsWith( entries[ "2009-114-4" ].Element( Atom + "summary" )!.Value, "Jaa 1 – Ei 2" );
    }

    [TestMethod]
    public void Feed_IsValidXml_WhenEmpty() {
        var feed = XDocument.Parse( AtomFeed.Build( [], "https://example.test" ) ).Root!;

        Assert.AreEqual( 0, feed.Elements( Atom + "entry" ).Count() );
        Assert.IsNotNull( feed.Element( Atom + "updated" ) );
    }
}
