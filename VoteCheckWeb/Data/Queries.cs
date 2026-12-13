using Microsoft.Data.Sqlite;

namespace VoteCheckWeb.Data;

public sealed record SessionSummary( string Id, string Date, string Title, string Subject,
    int Yes, int No, int Blank, int Absent ) {

    // Every member is accounted for exactly once, so the four counts total the chamber.
    // Absences are part of the picture on a site about what your representative does, so
    // they are shown in proportion rather than left out of the denominator.
    public int Total => Yes + No + Blank + Absent;

    // Members who actually registered a vote of some kind.
    public int Cast => Yes + No + Blank;

    // Which way the chamber leaned, or null when Jaa and Ei tie.
    //
    // Deliberately not "did it pass". Some questions need a qualified majority — a
    // constitutional amendment needs two thirds — so a plurality does not always decide the
    // outcome, and inferring passage from these numbers would be wrong in exactly the cases
    // that matter most. What the counts support is which side had more votes; that is all
    // this reports, and the page says it in those words.
    public string? Majority => Yes == No ? null : Yes > No ? VoteValue.Yes : VoteValue.No;

    // "2026-80-3" is {vpYear}-{sessionNumber}-{voteNumber}. The components exist as columns
    // as well, because chronological ordering needs them as integers, but a caller holding a
    // summary has the identifier and not the row — so they are read back off the identifier
    // rather than widening the projection every query shares.
    public int? SessionNumber => Component( 1 );
    public int? VoteNumber => Component( 2 );

    private int? Component( int index ) {
        var parts = Id.Split( '-' );
        return parts.Length == 3 && int.TryParse( parts[ index ], out var value ) ? value : null;
    }
}

// What arrived after a division the client already knows about. Total counts every one of
// them, while Sessions holds only the newest few. A client that tracks what its user has
// reviewed needs the full count even when the user has fallen further behind than any page
// it would want to download.
public sealed record SessionsAfter( string After, int Total, IReadOnlyList<SessionSummary> Sessions );

public sealed record MpSummary( int PersonNumber, string FirstName, string LastName, string Party );

public sealed record MpVote( string SessionId, string Date, string Title, string Vote );

// The matter a division decides a step of, as held in the mirror. Null keywords or outcome
// simply mean upstream had none, or the matter has not been fetched yet — the page shows what
// it has and says nothing about what it does not.
public sealed record Matter(
    string Id, string TypeName, string Title, string Outcome,
    IReadOnlyList<string> Keywords, string Url ) {

    // A matter row exists but holds nothing worth showing: recorded so it stops being retried,
    // which is not the same as having something to say about it.
    public bool IsEmpty =>
        Keywords.Count == 0 && Outcome.Length == 0 && Url.Length == 0 && TypeName.Length == 0;
}

public sealed record PartyDistribution( string Party, int Yes, int No, int Blank, int Absent );

// One row of a breakdown upstream computes for a division: the government or the
// opposition, or one electoral district.
public sealed record Split( string Name, int Yes, int No, int Blank, int Absent ) {
    public int Total => Yes + No + Blank + Absent;
}

// What one side of a division stood for, as the session's minutes put it. Context is a budget
// item ("30.20.20") when the minutes give one; Text is the proposal itself, or empty when the
// minutes do not state it — which is not the same as it being short.
public sealed record MinutesOption( string Label, string Context, string Text );

// A division as its session's minutes record it. Yes and No are null when the setup did not
// mark both sides in so many words; Setup is then the only thing to show.
public sealed record SessionMinutes( string Setup, string Outcome, MinutesOption? Yes, MinutesOption? No );

// The values of session_split.kind.
public static class SplitKind {
    public const string Government = "government";
    public const string District = "district";
}

public sealed record IndividualVote( int PersonNumber, string FirstName, string LastName, string Party, string Vote );

public sealed record MpProfile( MpSummary Mp, int TotalVotes, int Present, IReadOnlyList<MpVote> LatestVotes );

// Cross-division rollup for one MP — the "activity checker" the product is named for.
// AttendanceRate is null rather than 0 when there are no divisions at all, so "we hold no
// data for this member" stays distinguishable from "never turned up".
public sealed record MpActivity(
    MpSummary Mp, int TotalVotes, int Yes, int No, int Blank, int Absent, int Unknown ) {
    public int Present => Yes + No + Blank;
    public double? AttendanceRate => TotalVotes == 0 ? null : (double)Present / TotalVotes;
}

// Read-side queries against the SQLite cache. Every method opens its own
// short-lived connection; SQLite + WAL makes that cheap.
public sealed class Queries {

    public const string DefaultLanguage = "fi";

    // Only Finnish and Swedish are stored: upstream sends both on every division and no
    // English at all on the vote endpoints. Anything else resolves to Finnish rather than
    // returning blanks, matching how the rest of the surface degrades.
    public static bool IsSwedish( string? lang ) =>
        lang is not null && lang.Equals( "sv", StringComparison.OrdinalIgnoreCase );

    // Swedish falls back to Finnish per row when a translation is missing, so a partially
    // translated archive never renders empty headings.
    private const string LocalizedTitle =
        "CASE WHEN $sv = 1 AND s.title_sv <> '' THEN s.title_sv ELSE s.title END";
    private const string LocalizedSubject =
        "CASE WHEN $sv = 1 AND s.subject_sv <> '' THEN s.subject_sv ELSE s.subject END";

    private readonly Db _db;

    public Queries( Db db ) => _db = db;

    public IReadOnlyList<SessionSummary> LatestSessions( int count, string? lang = null ) {
        using var conn = _db.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            SELECT s.id, s.date, {LocalizedTitle}, {LocalizedSubject},
                   s.result_yes, s.result_no, s.result_blank, s.result_absent
            FROM session s WHERE s.cancelled = 0
            ORDER BY s.vp_year DESC, s.session_number DESC, s.vote_number DESC LIMIT $count
            """;
        cmd.Parameters.AddWithValue( "$count", count );
        cmd.Parameters.AddWithValue( "$sv", IsSwedish( lang ) ? 1 : 0 );
        return ReadSessions( cmd );
    }

    // Divisions after the given one, newest first, or null when that division is not held.
    // Null rather than "everything" for an unknown id: a client with a stale or mistyped
    // cursor would otherwise report the whole archive as unread.
    //
    // "After" means chronologically after, compared on the year/session/vote columns as a row
    // value, never on the identifier text. Annulled divisions are not counted, because no page
    // lists them, but one can still serve as the cursor, since it has a place in the sequence.
    public SessionsAfter? SessionsAfterId( string afterId, int count, string? lang = null ) {
        using var conn = _db.Open();

        const string Later = """
            FROM session s, ( SELECT vp_year, session_number, vote_number FROM session WHERE id = $after ) a
            WHERE s.cancelled = 0
              AND ( s.vp_year, s.session_number, s.vote_number ) > ( a.vp_year, a.session_number, a.vote_number )
            """;

        using ( var exists = conn.CreateCommand() ) {
            exists.CommandText = "SELECT 1 FROM session WHERE id = $after";
            exists.Parameters.AddWithValue( "$after", afterId );
            if ( exists.ExecuteScalar() is null ) return null;
        }

        int total;
        using ( var cmd = conn.CreateCommand() ) {
            cmd.CommandText = $"SELECT COUNT(*) {Later}";
            cmd.Parameters.AddWithValue( "$after", afterId );
            total = Convert.ToInt32( cmd.ExecuteScalar() );
        }

        using var list = conn.CreateCommand();
        list.CommandText = $"""
            SELECT s.id, s.date, {LocalizedTitle}, {LocalizedSubject},
                   s.result_yes, s.result_no, s.result_blank, s.result_absent
            {Later}
            ORDER BY s.vp_year DESC, s.session_number DESC, s.vote_number DESC LIMIT $count
            """;
        list.Parameters.AddWithValue( "$after", afterId );
        list.Parameters.AddWithValue( "$count", count );
        list.Parameters.AddWithValue( "$sv", IsSwedish( lang ) ? 1 : 0 );
        return new SessionsAfter( afterId, total, ReadSessions( list ) );
    }

    public IReadOnlyList<SessionSummary> SearchSessions( string query, int count, string? lang = null ) {
        using var conn = _db.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            SELECT s.id, s.date, {LocalizedTitle}, {LocalizedSubject},
                   s.result_yes, s.result_no, s.result_blank, s.result_absent
            FROM session_fts f JOIN session s ON s.seq = f.rowid
            WHERE session_fts MATCH $query AND s.cancelled = 0
            -- Rank the curated subject terms above the legal wording. A term was assigned to a
            -- matter because the matter is about it; a title merely containing the same word is
            -- usually a weaker match, and bill titles are long enough to collect words
            -- incidentally. bm25 takes a weight per column, so this needs no special case in
            -- the query itself. Negated because bm25 returns lower-is-better.
            ORDER BY bm25( session_fts, 1.0, 1.0, 3.0 ) LIMIT $count
            """;
        // Finnish compounds ("lakiehdotus") mean exact-token match misses most hits;
        // turn each word into a quoted prefix term: laki muutos -> "laki"* "muutos"*
        var terms = query.Split( ' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries )
            .Select( t => "\"" + t.Replace( "\"", "\"\"" ) + "\"*" );
        cmd.Parameters.AddWithValue( "$query", string.Join( " ", terms ) );
        cmd.Parameters.AddWithValue( "$count", count );
        cmd.Parameters.AddWithValue( "$sv", IsSwedish( lang ) ? 1 : 0 );
        return ReadSessions( cmd );
    }

    public SessionSummary? GetSession( string id, string? lang = null ) {
        using var conn = _db.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            SELECT s.id, s.date, {LocalizedTitle}, {LocalizedSubject},
                   s.result_yes, s.result_no, s.result_blank, s.result_absent
            FROM session s WHERE s.id = $id
            """;
        cmd.Parameters.AddWithValue( "$id", id );
        cmd.Parameters.AddWithValue( "$sv", IsSwedish( lang ) ? 1 : 0 );
        return ReadSessions( cmd ).FirstOrDefault();
    }

    // The matter a division decides a step of, or null when the division records no document
    // or the matter has not been fetched yet. Both are ordinary states early in a sync, so the
    // page has to render without one rather than treat it as an error.
    public Matter? GetMatterForSession( string sessionId ) {
        using var conn = _db.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT m.id, m.type_name, m.title, m.outcome, m.keywords, m.url
            FROM session s JOIN matter m ON m.id = s.doc_id
            WHERE s.id = $id
            """;
        cmd.Parameters.AddWithValue( "$id", sessionId );

        using var r = cmd.ExecuteReader();
        if ( !r.Read() ) return null;

        var keywords = r.GetString( 4 )
            .Split( '\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries );

        return new Matter( r.GetString( 0 ), r.GetString( 1 ), r.GetString( 2 ),
                           r.GetString( 3 ), keywords, r.GetString( 5 ) );
    }

    // The document identifier a division carries, even when its matter has not been fetched.
    // Enough to name and link the thing being decided on its own.
    public string? GetDocumentId( string sessionId ) {
        using var conn = _db.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT doc_id FROM session WHERE id = $id AND doc_id <> ''";
        cmd.Parameters.AddWithValue( "$id", sessionId );
        return cmd.ExecuteScalar() as string;
    }

    public IReadOnlyList<PartyDistribution> GetPartyDistribution( string sessionId ) {
        using var conn = _db.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT party,
                   SUM( vote = 'Jaa' ), SUM( vote = 'Ei' ),
                   SUM( vote = 'Tyhjä' ), SUM( vote = 'Poissa' )
            FROM vote WHERE session_id = $id
            GROUP BY party ORDER BY COUNT(*) DESC
            """;
        cmd.Parameters.AddWithValue( "$id", sessionId );
        var result = new List<PartyDistribution>();
        using var r = cmd.ExecuteReader();
        while ( r.Read() )
            result.Add( new PartyDistribution( r.GetString( 0 ), r.GetInt32( 1 ), r.GetInt32( 2 ), r.GetInt32( 3 ), r.GetInt32( 4 ) ) );
        return result;
    }

    // A breakdown upstream computed for this division, in upstream's order. Empty when the
    // division predates the table and the backfill has not reached it yet — an ordinary state
    // for a while after deployment, so the page must render without one.
    public IReadOnlyList<Split> GetSplits( string sessionId, string kind, string? lang = null ) {
        using var conn = _db.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT CASE WHEN $sv = 1 AND name_sv <> '' THEN name_sv ELSE name END,
                   yes, no, blank, absent
            FROM session_split
            WHERE session_id = $id AND kind = $kind
            ORDER BY ordinal
            """;
        cmd.Parameters.AddWithValue( "$id", sessionId );
        cmd.Parameters.AddWithValue( "$kind", kind );
        cmd.Parameters.AddWithValue( "$sv", IsSwedish( lang ) ? 1 : 0 );
        var result = new List<Split>();
        using var r = cmd.ExecuteReader();
        while ( r.Read() )
            result.Add( new Split( r.GetString( 0 ), r.GetInt32( 1 ), r.GetInt32( 2 ), r.GetInt32( 3 ), r.GetInt32( 4 ) ) );
        return result;
    }

    // What the minutes say about this division, or null until the sync has read them — which
    // for a recent division is hours, and for the archive is the first few cycles after the
    // table appeared.
    public SessionMinutes? GetMinutes( string sessionId ) {
        using var conn = _db.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT setup, outcome, yes_label, yes_context, yes_text, no_label, no_context, no_text
            FROM session_minutes WHERE session_id = $id
            """;
        cmd.Parameters.AddWithValue( "$id", sessionId );

        using var r = cmd.ExecuteReader();
        if ( !r.Read() ) return null;

        MinutesOption? Option( int at ) =>
            r.GetString( at ).Length == 0
                ? null
                : new MinutesOption( r.GetString( at ), r.GetString( at + 1 ), r.GetString( at + 2 ) );

        var yes = Option( 2 );
        var no = Option( 5 );
        return new SessionMinutes( r.GetString( 0 ), r.GetString( 1 ),
            yes != null && no != null ? yes : null,
            yes != null && no != null ? no : null );
    }

    public IReadOnlyList<IndividualVote> GetIndividualVotes( string sessionId, string? party = null ) {
        using var conn = _db.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT v.person_number, m.first_name, m.last_name, v.party, v.vote
            FROM vote v JOIN mp m ON m.person_number = v.person_number
            WHERE v.session_id = $id AND ( $party IS NULL OR v.party = $party COLLATE NOCASE )
            ORDER BY m.last_name, m.first_name
            """;
        cmd.Parameters.AddWithValue( "$id", sessionId );
        cmd.Parameters.AddWithValue( "$party", (object?)party ?? DBNull.Value );
        var result = new List<IndividualVote>();
        using var r = cmd.ExecuteReader();
        while ( r.Read() )
            result.Add( new IndividualVote( r.GetInt32( 0 ), r.GetString( 1 ), r.GetString( 2 ), r.GetString( 3 ), r.GetString( 4 ) ) );
        return result;
    }

    public IReadOnlyList<MpSummary> FindMps( string? nameFilter = null ) {
        using var conn = _db.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT person_number, first_name, last_name, party FROM mp
            WHERE $filter IS NULL OR last_name LIKE $filter || '%' COLLATE NOCASE
            ORDER BY last_name, first_name
            """;
        cmd.Parameters.AddWithValue( "$filter", (object?)nameFilter ?? DBNull.Value );
        var result = new List<MpSummary>();
        using var r = cmd.ExecuteReader();
        while ( r.Read() )
            result.Add( new MpSummary( r.GetInt32( 0 ), r.GetString( 1 ), r.GetString( 2 ), r.GetString( 3 ) ) );
        return result;
    }

    public MpProfile? GetMpProfile( int personNumber, int latestCount, string? lang = null ) {
        using var conn = _db.Open();

        MpSummary? mp;
        using ( var cmd = conn.CreateCommand() ) {
            cmd.CommandText = "SELECT person_number, first_name, last_name, party FROM mp WHERE person_number = $pn";
            cmd.Parameters.AddWithValue( "$pn", personNumber );
            using var r = cmd.ExecuteReader();
            mp = r.Read() ? new MpSummary( r.GetInt32( 0 ), r.GetString( 1 ), r.GetString( 2 ), r.GetString( 3 ) ) : null;
        }
        if ( mp == null ) return null;

        int total, present;
        using ( var cmd = conn.CreateCommand() ) {
            // Annulled divisions are excluded here for the same reason as in GetMpActivity,
            // and so the two never disagree about one member's attendance.
            cmd.CommandText = """
                SELECT COUNT(*), SUM( v.vote != 'Poissa' )
                FROM vote v JOIN session s ON s.id = v.session_id
                WHERE v.person_number = $pn AND s.cancelled = 0
                """;
            cmd.Parameters.AddWithValue( "$pn", personNumber );
            using var r = cmd.ExecuteReader();
            r.Read();
            total = r.GetInt32( 0 );
            present = total > 0 ? r.GetInt32( 1 ) : 0;
        }

        var latest = new List<MpVote>();
        using ( var cmd = conn.CreateCommand() ) {
            cmd.CommandText = $"""
                SELECT s.id, s.date, {LocalizedTitle}, v.vote
                FROM vote v JOIN session s ON s.id = v.session_id
                WHERE v.person_number = $pn AND s.cancelled = 0
                ORDER BY s.vp_year DESC, s.session_number DESC, s.vote_number DESC LIMIT $count
                """;
            cmd.Parameters.AddWithValue( "$pn", personNumber );
            cmd.Parameters.AddWithValue( "$count", latestCount );
            cmd.Parameters.AddWithValue( "$sv", IsSwedish( lang ) ? 1 : 0 );
            using var r = cmd.ExecuteReader();
            while ( r.Read() )
                latest.Add( new MpVote( r.GetString( 0 ), r.GetString( 1 ), r.GetString( 2 ), r.GetString( 3 ) ) );
        }

        return new MpProfile( mp, total, present, latest );
    }

    // Cross-division rollup behind /api/v1/mps/{id}/activity. Annulled divisions are
    // excluded: they were struck from the record, so counting them would penalise a member
    // for a vote that officially did not happen.
    public MpActivity? GetMpActivity( int personNumber ) {
        using var conn = _db.Open();

        MpSummary? mp;
        using ( var cmd = conn.CreateCommand() ) {
            cmd.CommandText = "SELECT person_number, first_name, last_name, party FROM mp WHERE person_number = $pn";
            cmd.Parameters.AddWithValue( "$pn", personNumber );
            using var r = cmd.ExecuteReader();
            mp = r.Read() ? new MpSummary( r.GetInt32( 0 ), r.GetString( 1 ), r.GetString( 2 ), r.GetString( 3 ) ) : null;
        }
        if ( mp == null ) return null;

        using ( var cmd = conn.CreateCommand() ) {
            cmd.CommandText = """
                SELECT COUNT(*),
                       SUM( v.vote = 'Jaa' ), SUM( v.vote = 'Ei' ),
                       SUM( v.vote = 'Tyhjä' ), SUM( v.vote = 'Poissa' ),
                       SUM( v.vote NOT IN ( 'Jaa', 'Ei', 'Tyhjä', 'Poissa' ) )
                FROM vote v JOIN session s ON s.id = v.session_id
                WHERE v.person_number = $pn AND s.cancelled = 0
                """;
            cmd.Parameters.AddWithValue( "$pn", personNumber );
            using var r = cmd.ExecuteReader();
            r.Read();
            var total = r.GetInt32( 0 );
            return total == 0
                ? new MpActivity( mp, 0, 0, 0, 0, 0, 0 )
                : new MpActivity( mp, total, r.GetInt32( 1 ), r.GetInt32( 2 ),
                    r.GetInt32( 3 ), r.GetInt32( 4 ), r.GetInt32( 5 ) );
        }
    }

    // Every indexable permalink, for the sitemap. Annulled divisions are excluded: they
    // resolve, but pointing crawlers at a struck vote is not useful.
    public IReadOnlyList<(string Loc, string LastModified)> GetSitemapEntries( int limit = 40000 ) {
        using var conn = _db.Open();
        var entries = new List<(string, string)>();

        using ( var cmd = conn.CreateCommand() ) {
            cmd.CommandText = """
                SELECT id, date FROM session WHERE cancelled = 0
                ORDER BY vp_year DESC, session_number DESC, vote_number DESC LIMIT $limit
                """;
            cmd.Parameters.AddWithValue( "$limit", limit );
            using var r = cmd.ExecuteReader();
            while ( r.Read() )
                entries.Add( ( $"/vote/{r.GetString( 0 )}", r.GetString( 1 ) ) );
        }

        using ( var cmd = conn.CreateCommand() ) {
            // An MP page changes whenever they vote, so date it by their latest division.
            cmd.CommandText = """
                SELECT m.person_number, COALESCE( MAX( s.date ), '' )
                FROM mp m
                LEFT JOIN vote v ON v.person_number = m.person_number
                LEFT JOIN session s ON s.id = v.session_id
                GROUP BY m.person_number
                """;
            using var r = cmd.ExecuteReader();
            while ( r.Read() )
                entries.Add( ( $"/mp/{r.GetInt32( 0 )}", r.GetString( 1 ) ) );
        }

        return entries;
    }

    private static IReadOnlyList<SessionSummary> ReadSessions( SqliteCommand cmd ) {
        var result = new List<SessionSummary>();
        using var r = cmd.ExecuteReader();
        while ( r.Read() )
            result.Add( new SessionSummary( r.GetString( 0 ), r.GetString( 1 ), r.GetString( 2 ), r.GetString( 3 ),
                r.GetInt32( 4 ), r.GetInt32( 5 ), r.GetInt32( 6 ), r.GetInt32( 7 ) ) );
        return result;
    }
}
