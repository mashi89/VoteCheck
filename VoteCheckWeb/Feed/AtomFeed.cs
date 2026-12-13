using System.Xml.Linq;
using VoteCheckWeb.Data;
using VoteCheckWeb.Pages;

namespace VoteCheckWeb.Feed;

// The latest divisions as Atom, so a feed reader, a desktop widget or anything else that can
// poll a URL learns about a new vote without scraping the front page.
//
// Atom rather than RSS 2.0 because Atom requires a stable id per entry and says exactly how
// dates are written. Those two are what a reader uses to decide that an entry is new. Every
// mainstream reader takes either format.
public static class AtomFeed {

    private static readonly XNamespace Ns = "http://www.w3.org/2005/Atom";

    public static string Build( IReadOnlyList<SessionSummary> sessions, string origin ) {
        // Upstream gives a sitting's calendar date and no time of day. Atom requires a full
        // timestamp, so each entry gets midnight UTC on that date. Every division of a
        // sitting then shares one timestamp, and their order is carried by document order,
        // newest first, as the front page has it.
        static string Stamp( string date ) => $"{Format.Iso( date )}T00:00:00Z";

        var updated = sessions.Count > 0
            ? Stamp( sessions[ 0 ].Date )
            // An empty mirror still has to state when the feed changed; "now" is honest for a
            // feed that is being filled.
            : DateTimeOffset.UtcNow.ToString( "yyyy-MM-ddTHH:mm:ssZ" );

        var feed = new XElement( Ns + "feed",
            new XAttribute( XNamespace.Xml + "lang", "fi" ),
            new XElement( Ns + "title", "Edustajavahti — eduskunnan äänestykset" ),
            new XElement( Ns + "subtitle", "Eduskunnan viimeisimmät täysistuntoäänestykset." ),
            new XElement( Ns + "id", $"{origin}/" ),
            new XElement( Ns + "link", new XAttribute( "rel", "self" ),
                new XAttribute( "type", "application/atom+xml" ), new XAttribute( "href", $"{origin}/feed.xml" ) ),
            new XElement( Ns + "link", new XAttribute( "rel", "alternate" ),
                new XAttribute( "type", "text/html" ), new XAttribute( "href", $"{origin}/" ) ),
            new XElement( Ns + "updated", updated ),
            new XElement( Ns + "author", new XElement( Ns + "name", "Edustajavahti" ) ),
            sessions.Select( s => Entry( s, origin, Stamp( s.Date ) ) ) );

        return new XDeclaration( "1.0", "utf-8", null ) + "\n" + feed;
    }

    private static XElement Entry( SessionSummary s, string origin, string stamp ) {
        var permalink = $"{origin}/vote/{s.Id}";
        // The subject heads the entry, as it heads the division in the site's lists. The
        // procedural title is the fallback for the few divisions upstream leaves without one.
        var headline = string.IsNullOrWhiteSpace( s.Subject ) ? s.Title : s.Subject;

        var where = s.SessionNumber != null && s.VoteNumber != null
            ? $" · Täysistunto {s.SessionNumber}, äänestys {s.VoteNumber}"
            : "";
        // The tally comes first, as in the vote page's social card, because a notification
        // truncates the end.
        var summary = $"Jaa {s.Yes} – Ei {s.No} · Tyhjä {s.Blank} · Poissa {s.Absent}"
            + $" · {Format.Date( s.Date )}{where}";
        if ( !string.IsNullOrWhiteSpace( s.Title ) && s.Title != headline )
            summary += $"\n{s.Title}";

        return new XElement( Ns + "entry",
            // The permalink is the id. It is unique and never reused, and a reader that has
            // seen it once will not notify about it again.
            new XElement( Ns + "id", permalink ),
            new XElement( Ns + "title", headline ),
            new XElement( Ns + "link", new XAttribute( "rel", "alternate" ),
                new XAttribute( "type", "text/html" ), new XAttribute( "href", permalink ) ),
            new XElement( Ns + "updated", stamp ),
            new XElement( Ns + "published", stamp ),
            new XElement( Ns + "summary", summary ) );
    }
}
