using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace VoteCheck.Core.Models
{
    // A plenary session's minutes (Pöytäkirja, "PTK 108/2026 vp"), read for what a division
    // payload does not say: what each side of a vote stood for, in the parliament's own words.
    //
    // The division payload names the options as a procedural title — "mietintö JAA / 2 EI" —
    // and stops there. The minutes state the setup ("Mietintö ”jaa”, Hanna Sarkkisen ehdotus 2
    // ”ei”."), the outcome ("Eduskunta hyväksyi mietinnön."), and in the same item the text of
    // the proposals made in the debate. Every vote is tagged with its session and vote number,
    // so it joins to a division exactly rather than by matching titles.
    //
    // Only the full session document carries every vote. The per-matter items
    // (Pöytäkirjan asiakohta) leave out the annual budget's per-chapter votes, which are two
    // thirds of the archive. See docs/eduskunta-api.md.
    public sealed class Poytakirja
    {
        public string Edktunnus { get; set; } = "";

        public IReadOnlyList<PoytakirjaAanestys> Aanestykset { get; set; } = new List<PoytakirjaAanestys>();

        private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(100);

        // "1) Hanna Sarkkisen ehdotus 2 ”jaa”, Saara Hyrkön ehdotus 7 ”ei”." The numbered prefix
        // appears when one question takes several votes. Only a setup that marks both sides in
        // so many words is read; anything else keeps its wording and resolves no options.
        private static readonly Regex Setup = new(
            @"^(?:\d+\)\s*)?(?<yes>.+?)\s*[”""“]jaa[”""“]\s*[,;]\s*(?<no>.+?)\s*[”""“]ei[”""“]\s*\.?$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexTimeout);

        // "2. Hanna Sarkkinen (vas) Minja Koskelan (vas) kannattamana 30.20.20: Lausumaehdotus: …"
        // — a proposal from the numbered list a budget item states before its votes. The party
        // in brackets is required: it is the only thing that separates the proposer's name
        // from their seconder's. The space after the number is sometimes left out: "11.Joona …".
        private static readonly Regex NumberedLine = new(
            @"^(?<n>\d+)\.\s*(?<owner>[^()\d][^()]*?)\s*\([^)]*\)\s+.+?\bkannattamana\s*(?<context>[^:]*?)\s*:\s*(?<text>.+)$",
            RegexOptions.CultureInvariant, RegexTimeout);

        private const string InSentence = @"(?:[^.]|(?<=\d)\.(?=\s*[\d—–-]|\s+\p{Ll}))";

        // A proposal to send a matter to another committee than the Speaker's Council proposed.
        private const string AgainstSpeakers = @"(?:vastoin\s+puhemiesneuvoston\s+ehdotusta\s+)?";

        // "Keskustelussa edustaja Lauri Lyly on edustaja Tiina Elon kannattamana ehdottanut,
        // että lakiehdotukset hyväksytään vastalauseen 1 mukaisena." — a sentence recording
        // proposals made in the debate. Several can share one paragraph, so each runs to its own
        // full stop, and only to one that ends a sentence: what follows is a capital, a bracket,
        // a dash ("— Selonteko ruotsiksi.") or nothing. A full stop inside an abbreviation would
        // otherwise cut the proposal short, and a truncated proposal is a different proposal;
        // such a sentence is skipped instead. The one that is read through is the stop after a
        // number that the sentence goes on from: "1. lakiehdotus", "19.3.2024", "1.—3.".
        private static readonly Regex ProposalSentence = new(
            @"\b(?:(?:[Yy]leis)?[Kk]eskustelussa|(?:Lisäksi|Ja)(?=\s+edustaja\b))\s+(?<body>" + InSentence + @"*?\bkannattamana\s+" + AgainstSpeakers + @"(?:ehdottanut|tehnyt)\b" + InSentence + @"*\.)(?=\s+\p{Lu}|\s*[(—–-]|\s*$)",
            RegexOptions.CultureInvariant, RegexTimeout);

        // One sentence can carry two members' proposals: "…vastalauseen 1 mukaisena, ja edustaja
        // Hilkka Kemppi on edustaja … kannattamana ehdottanut, että …" — with the comma or
        // without it ("…neljä lausumaehdotusta ja edustaja Johannes Yrttiaho on …"). This is
        // where they part.
        private static readonly Regex ClauseBreak = new(
            @"(?:,\s+(?:ja\s+)?|\s+ja\s+)(?=(?:edustaja\s+)?\p{Lu}[\p{L}\-]*(?:\s+\p{Lu}[\p{L}\-]*)+\s+on\s[^,]*\bkannattamana\b)",
            RegexOptions.CultureInvariant, RegexTimeout);

        // The same with the verb ahead of the names: "Lisäksi keskustelussa on Kim Berg Laura
        // Meriluodon kannattamana tehnyt … ja Pekka Aittakumpu Vesa Kallion kannattamana …". The
        // members after the first may leave the verb to be understood.
        private static readonly Regex VerbFirst = new(
            @"^(?:on|ovat)\s+(?=(?:edustaja\s+)?\p{Lu})", RegexOptions.CultureInvariant, RegexTimeout);
        private static readonly Regex VerbFirstBreak = new(
            @"(?:,\s+(?:ja\s+)?|\s+ja\s+)(?=(?:edustaja\s+)?\p{Lu}[\p{L}\-]*(?:\s+(?:edustaja\s+)?\p{Lu}[\p{L}\-]*)+\s+kannattamana\b)",
            RegexOptions.CultureInvariant, RegexTimeout);
        private static readonly Regex VerbFirstClause = new(
            @"^(?<who>.+?)\s+kannattamana\s+(?:(?<verb>tehnyt|ehdottanut,)\s+)?(?<what>.+)$",
            RegexOptions.CultureInvariant, RegexTimeout);

        // "edustaja Tiina Elo on edustaja Krista Mikkosen kannattamana ehdottanut, että …"
        private static readonly Regex DescribedClause = new(
            @"^(?:edustaja\s+)?(?<owner>[^,]+?)\s+on\s+.*?\bkannattamana\s+" + AgainstSpeakers + @"ehdottanut,\s+että\s+(?<text>.+?)[.,]?$",
            RegexOptions.CultureInvariant, RegexTimeout);

        // "edustaja Tiina Elo on … kannattamana tehnyt vastalauseen 1 mukaiset neljä
        // lausumaehdotusta" — statements taken over from a dissenting opinion, whose words are in
        // the committee report. The member's "ehdotus 2" is then the dissent's statement 2.
        // "Vastalauseen mukaiset lausumaehdotukset" are all of them. More can follow that are not
        // the dissent's: "… ja lisäksi kaksi lausumaehdotusta, jotka on toimitettu edustajille".
        private static readonly Regex DissentClause = new(
            @"^(?:edustaja\s+)?(?<owner>[^,]+?)\s+on\s+.*?\bkannattamana\s+tehnyt\s+vastalauseen\s+(?:(?<v>\d+)\s+)?mukais(?:en\s+lausumaehdotuksen|et\s+(?<k>\S+)\s+lausumaehdotusta|et\s+(?<all>lausumaehdotukset))(?<more>\s+ja\s+lisäksi\s+.+)?[.,]?$",
            RegexOptions.CultureInvariant, RegexTimeout);

        // A member's statements that did not come from a dissent, or not in a way this reads:
        // "… kannattamana tehnyt kolme lausumaehdotusta, jotka on monistettuna jaettu". Someone
        // with both kinds has two statements numbered 1.
        private static readonly Regex OtherStatements = new(
            @"^(?:edustaja\s+)?(?<owner>[^,]+?)\s+on\s+.*?\bkannattamana\s+tehnyt\b.*\b(?:lausuma|kannanotto)ehdotu",
            RegexOptions.CultureInvariant, RegexTimeout);

        // Those of them that were handed out in the chamber: "tehnyt kaksi lausumaehdotusta, jotka
        // on toimitettu edustajille", "… lausumaehdotuksen, joka on monistettuna jaettu". Their
        // wording is in an attachment to the minutes. Also as what follows a dissent's: "ja lisäksi
        // kaksi lausumaehdotusta, jotka …".
        private static readonly Regex HandedOut = new(
            @"(?:\bkannattamana\s+tehnyt|^\s+ja\s+lisäksi)\s+(?:(?:lausuma|kannanotto)ehdotuksen,\s+joka|(?<k>\S+)\s+lausumaehdotusta,\s+jotka)\s+on\s+(?:monist\w+\s+|edustajille\s+)?(?:jaettu|toimitettu)\b",
            RegexOptions.CultureInvariant, RegexTimeout);

        // "edustaja Matias Mäkynen on … kannattamana tehnyt ehdotuksen epäluottamuslauseen
        // antamisesta ministeri Arto Satoselle"
        private static readonly Regex NoConfidenceClause = new(
            @"^(?:edustaja\s+)?(?<owner>[^,]+?)\s+on\s+.*?\bkannattamana\s+tehnyt\s+ehdotuksen\s+(?<what>epäluottamu\w+\s+antamisesta\s+[^,.]+)[.,]?$",
            RegexOptions.CultureInvariant, RegexTimeout);

        // The same from several members at once: "Keskustelussa ovat edustaja Markus Lohi edustaja
        // Eeva Kallin kannattamana ja edustaja … kannattamana tehneet ehdotukset
        // epäluottamuslauseen antamisesta valtioneuvostolle." The last can be someone nobody
        // seconded ("… ja edustaja Mai Kivelä tehneet"), whose motion is not voted on.
        private static readonly Regex NoConfidenceTogether = new(
            @"\b[Kk]eskustelussa\s+ovat\s+(?<who>[^.]+?)\s+kannattamana(?:\s+ja\s+(?:edustaja\s+)?\p{Lu}\S+\s+\p{Lu}\S+)?\s+tehneet\s+ehdotukset\s+(?<what>epäluottamu\w+\s+antamisesta\s+[^,.]+)\.",
            RegexOptions.CultureInvariant, RegexTimeout);
        private static readonly Regex NextProposer = new(
            @"\s+kannattamana(?:,\s+ja|,|\s+ja)\s+", RegexOptions.CultureInvariant, RegexTimeout);

        // Proposer and seconder, told apart by the title before the second or, without titles,
        // by there being two names of two words each.
        private static readonly Regex ProposerAndSeconder = new(
            @"^(?:edustaja\s+(?<owner>.+?)\s+edustaja\s+(?<seconder>.+)|(?<owner>\p{Lu}\S+\s+\p{Lu}\S+)\s+(?<seconder>\p{Lu}\S+\s+\p{Lu}\S+))$",
            RegexOptions.CultureInvariant, RegexTimeout);

        // A described proposal to adopt the laws as a dissent has them: "Lakiehdotukset
        // hyväksytään vastalauseen 1 mukaisina." On a section vote its words for that section
        // are in the dissent.
        private static readonly Regex AdoptDissent = new(
            @"^(?:\d+\.\s*(?:[—–-]\s*|ja\s+)?)*[Ll]akiehdotu\w*\s+hyväksytään\s+vastalauseen\s+(?:(?<v>\d+)\s+)?mukais",
            RegexOptions.CultureInvariant, RegexTimeout);

        // "Mietinnön lausumaehdotus 1" — the committee's own statement, in its report.
        private static readonly Regex CommitteeStatement = new(
            @"^Mietinnön\s+lausumaehdotus\s+(?<n>\d+)$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexTimeout);

        // "Lakiehdotus hylätään.", "1.—3. lakiehdotus hylätään."
        private static readonly Regex RejectsLaw = new(
            @"^[^,]*\blakiehdotu\w*\s+hylätään\.$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexTimeout);

        // The headings a section vote stands under: "1. lakiehdotus", then "24 §".
        private static readonly Regex LawHeading = new(
            @"^(?<n>\d+)\.\s*lakiehdotus$", RegexOptions.CultureInvariant, RegexTimeout);
        private static readonly Regex SectionHeading = new(
            @"^\d+\s*[a-z]?\s*§$", RegexOptions.CultureInvariant, RegexTimeout);

        // Finnish counts up to fifteen, as the minutes write them.
        private static readonly string[] Counts =
        {
            "nolla", "yksi", "kaksi", "kolme", "neljä", "viisi", "kuusi", "seitsemän", "kahdeksan",
            "yhdeksän", "kymmenen", "yksitoista", "kaksitoista", "kolmetoista", "neljätoista", "viisitoista",
        };

        // A side naming one member's proposal: "Lauri Lylyn ehdotus", "Hanna Sarkkisen ehdotus 2",
        // "Kim Bergin lausumaehdotus 3", "Ilmari Nurmisen vastalauseen 2 mukainen ehdotus 1",
        // "edustaja Lylyn lausumaehdotus 2", "Saara Hyrkön edustajille toimitettu ehdotus 1".
        private static readonly Regex OwnedSide = new(
            @"^(?:(?:edustaja\s+|ed\.\s+)(?<owner>\p{Lu}[\p{L}\-]*)|(?:edustaja\s+|ed\.\s+)?(?<owner>\p{Lu}[\p{L}\-]*(?:\s+\p{Lu}[\p{L}\-]*)+))\s+(?<dissent>vastalauseen\s+(?:(?<v>\d+)\s+)?mukainen\s+)?(?<handed>(?:monisteena|edustajille)\s+(?:jaettu|toimitettu)\s+)?(?:lausuma|muutos|kannanotto)?ehdotus(?:\s+(?<n>\d+))?$",
            RegexOptions.CultureInvariant, RegexTimeout);

        // A side naming several members' proposals, voted on together because they say the same
        // or compete with the same thing: "Saara Hyrkön ehdotus 9 ja Hanna Sarkkisen ehdotus 10",
        // "Petri Honkosen ja Saara Hyrkön ehdotukset".
        private static readonly Regex SideBreak = new(
            @",\s+(?:ja\s+)?|\s+ja\s+", RegexOptions.CultureInvariant, RegexTimeout);
        private static readonly Regex SharedNoun = new(
            @"\s+(?<noun>(?:lausuma)?ehdotu)kset$", RegexOptions.CultureInvariant, RegexTimeout);

        private static readonly Regex Whitespace = new(@"\s+", RegexOptions.CultureInvariant, RegexTimeout);

        // Reads every vote out of a session's minutes. Malformed XML is an upstream fault this
        // caller cannot fix, so it reads as "nothing here" rather than an exception.
        public static Poytakirja Parse(string edktunnus, string xml)
        {
            var minutes = new Poytakirja { Edktunnus = edktunnus };
            XDocument document;
            try
            {
                document = XDocument.Parse(xml);
            }
            catch (XmlException)
            {
                return minutes;
            }

            var votes = new List<PoytakirjaAanestys>();
            var seen = new HashSet<(int, int, int)>();

            // An item is the scope a proposal's number means anything in: "ehdotus 2" in one item
            // is not "ehdotus 2" in the next. Matters are Asiakohta; the annual budget's chapters
            // are MuuAsiakohta, each with its own numbered list — and they hold most of the
            // archive's votes, so missing them would miss two thirds of it.
            //
            // Each vote and each paragraph belongs to its nearest item, so an item that ever held
            // another would not borrow the inner one's numbered list. A document with no items at
            // all is read as one.
            XElement? ItemOf(XElement e) =>
                e.Ancestors().FirstOrDefault(a => a.Name.LocalName.EndsWith("Asiakohta", StringComparison.Ordinal))
                ?? document.Root;

            var votesByItem = document.Descendants()
                .Where(e => e.Name.LocalName == "AanestysKappaleKooste")
                .GroupBy(ItemOf);

            foreach (var votesHere in votesByItem)
            {
                var item = votesHere.Key!;
                var paragraphs = item.Descendants()
                    .Where(e => e.Name.LocalName == "KappaleKooste"
                                && ItemOf(e) == item
                                && !e.Ancestors().Any(a => a.Name.LocalName == "AanestysKappaleKooste"))
                    .Select(Text)
                    .ToList();

                var context = DebateProposals(paragraphs) with { Numbered = NumberedProposals(paragraphs) };

                // The committee report the item is decided on, which holds the texts the minutes
                // only refer to. One or none: an item naming two is not one to guess within.
                var reports = item.Descendants()
                    .Where(e => e.Name.LocalName == "KohtaAsiakirja"
                                && Text(e.Descendants().FirstOrDefault(d => d.Name.LocalName == "AsiakirjatyyppiNimi")) == "Valiokunnan mietintö")
                    .Select(e => Text(e.Descendants().FirstOrDefault(d => d.Name.LocalName == "EduskuntaTunnus")))
                    .Where(id => id.Length > 0)
                    .Distinct()
                    .ToList();
                var report = reports.Count == 1 ? reports[0] : "";

                // Likewise the attachment with what members handed out during the item.
                var attachments = item.Descendants()
                    .Where(e => e.Name.LocalName == "KohtaAsiakirja"
                                && Text(e.Descendants().FirstOrDefault(d => d.Name.LocalName == "AsiakirjatyyppiNimi")) == "Pöytäkirjan liite")
                    .ToList();
                if (attachments.Count == 1 && Attribute(attachments[0], "hyperlinkkiKoodi") is { Length: > 0 } link)
                {
                    var name = Text(attachments[0].Descendants().FirstOrDefault(d => d.Name.LocalName == "TarkenneTeksti"));
                    context = context with { Attachment = (link, name.Length > 0 ? $"Pöytäkirjan {char.ToLowerInvariant(name[0])}{name[1..]}" : "Pöytäkirjan liite") };
                }

                foreach (var element in votesHere)
                {
                    var vote = ReadVote(element, context);
                    if (vote != null)
                        vote.Mietinto = report;
                    if (vote != null && seen.Add((vote.Valtiopaivavuosi, vote.Istuntonumero, vote.Aanestysnumero)))
                        votes.Add(vote);
                }
            }

            minutes.Aanestykset = votes;
            return minutes;
        }

        private static PoytakirjaAanestys? ReadVote(XElement element, ItemContext context)
        {
            var reference = element.Descendants().FirstOrDefault(e => e.Name.LocalName == "AanestysViite");
            if (reference == null)
                return null;

            if (!int.TryParse(Attribute(reference, "valtiopaivavuosiNroTeksti"), out var year)
                || !int.TryParse(Attribute(reference, "kokousNroTeksti"), out var session)
                || !int.TryParse(Attribute(reference, "aanestysNroTeksti"), out var number))
                return null;

            var result = element.Elements().FirstOrDefault(e => e.Name.LocalName == "AanestysTulos");

            // The setup is what comes before the result, the outcome what follows it:
            //   Mietintö ”jaa”, Lauri Lylyn ehdotus ”ei”. <AanestysTulos/> Eduskunta hyväksyi mietinnön.
            var setup = Collapse(string.Concat(element.Nodes()
                .TakeWhile(n => n != result)
                .Select(NodeText)));
            var outcome = result == null
                ? ""
                : Collapse(string.Concat(result.NodesAfterSelf().Select(NodeText)));

            // After an accept-or-reject vote the decision often stands as the next paragraph
            // instead: "Eduskunta hyväksyi … lakiehdotukset."
            if (outcome.Length == 0
                && element.ElementsAfterSelf().FirstOrDefault() is { } next
                && next.Name.LocalName == "KappaleKooste")
            {
                var text = Text(next);
                if (text.StartsWith("Eduskunta ", StringComparison.Ordinal))
                    outcome = text;
            }

            var vote = new PoytakirjaAanestys
            {
                Valtiopaivavuosi = year,
                Istuntonumero = session,
                Aanestysnumero = number,
                Asettelu = setup,
                Tulos = outcome,
            };

            Match match;
            try
            {
                match = Setup.Match(setup);
            }
            catch (RegexMatchTimeoutException)
            {
                return vote;
            }

            // "…valinta pääministeriksi ”jaa”; joka ei kannata valintaa, äänestää ”ei”." names
            // no Ei option, it explains how to vote against. Left as the setup alone.
            if (match.Success && !match.Groups["no"].Value.StartsWith("joka ", StringComparison.OrdinalIgnoreCase))
            {
                var section = SectionOf(element);
                vote.Jaa = Option(match.Groups["yes"].Value, context, section);
                vote.Ei = Option(match.Groups["no"].Value, context, section);
            }

            return vote;
        }

        // The law and section a vote decides, when it is a section vote: the paragraph straight
        // before it is the section ("24 §"), and the law is the nearest "1. lakiehdotus" above
        // that within the same stretch of proceedings. Anything less certain is not a section
        // vote as far as this is concerned.
        private static (int? Law, string? Section)? SectionOf(XElement vote)
        {
            var before = vote.ElementsBeforeSelf().Reverse().ToList();
            if (before.Count == 0 || before[0].Name.LocalName != "KappaleKooste")
                return null;

            var heading = Text(before[0]);
            if (!SectionHeading.IsMatch(heading))
                return null;

            int? law = null;
            foreach (var e in before.Skip(1))
            {
                // The Speaker opening a new question ends the stretch the heading applies to.
                if (e.Name.LocalName == "PuheenjohtajaRepliikki")
                    break;
                if (e.Name.LocalName == "KappaleKooste" && LawHeading.Match(Text(e)) is { Success: true } m)
                {
                    law = int.Parse(m.Groups["n"].Value);
                    break;
                }
            }

            return (law, Mietinto.Normalise(heading));
        }

        // One side of a vote, with the proposal's text when the same item states it and names
        // the same member, or a pointer into the committee report when the minutes only refer
        // to it there. A number alone is not enough to attach a text: the name has to agree
        // too, because a wrong text beside a vote is worse than none.
        private static PoytakirjaVaihtoehto Option(string side, ItemContext context, (int? Law, string? Section)? section)
        {
            var label = Collapse(side);
            var option = new PoytakirjaVaihtoehto { Nimi = label };

            Match match;
            try
            {
                if (CommitteeStatement.Match(label) is { Success: true } statement)
                {
                    option.Viite = new MietintoViite { Lausuma = int.Parse(statement.Groups["n"].Value) };
                    return option;
                }

                if (section is { } s
                    && (label.Equals("Mietintö", StringComparison.OrdinalIgnoreCase)
                        || label.Equals("Valiokunnan ehdotus", StringComparison.OrdinalIgnoreCase)))
                {
                    option.Viite = new MietintoViite { Laki = s.Law, Pykala = s.Section };
                    return option;
                }

                match = OwnedSide.Match(label);
            }
            catch (RegexMatchTimeoutException)
            {
                return option;
            }
            if (!match.Success)
            {
                option.Osat = Parts(label).Select(part => Option(part, context, section)).ToList();
                return option;
            }

            var owner = match.Groups["owner"].Value;
            if (!owner.Contains(' '))
            {
                // A surname alone names someone only when one proposer in the item has it.
                var sharing = context.Proposers.Where(p => SameSurname(p, owner)).Distinct().ToList();
                if (sharing.Count != 1)
                    return option;
                owner = sharing[0];
            }

            var fromDissent = context.Dissents.Where(d => SameMember(d.Owner, owner)).ToList();
            var handedOut = context.HandedOut.Where(h => SameMember(h.Owner, owner)).ToList();
            // Handed-out texts are theirs for certain when the side says so, or when they made
            // no others that carry a number of their own.
            var ownStatements = context.OtherStatements.Count(o => SameMember(o, owner));
            // A side without a number can mean the first. One whose number cannot be read means
            // none of them.
            int? stated = !match.Groups["n"].Success ? 1 : int.TryParse(match.Groups["n"].Value, out var parsed) ? parsed : null;
            LiiteViite? InAttachment() =>
                !match.Groups["dissent"].Success && context.Attachment is { } a && handedOut.Count == 1 && stated is { } n && n <= handedOut[0].Count
                && (match.Groups["handed"].Success || (fromDissent.Count == 0 && ownStatements == 1))
                    ? new LiiteViite { Edktunnus = a.Id, Nimi = a.Name, Tekija = handedOut[0].Owner, Numero = n, Maara = handedOut[0].Count }
                    : null;

            if (match.Groups["handed"].Success)
            {
                option.Liite = InAttachment();
                // An amendment handed out is one the debate's record describes in words.
                if (option.Liite == null && !match.Groups["n"].Success && handedOut.Count == 0
                    && context.Described.Where(d => SameMember(d.Owner, owner)).ToList() is { Count: 1 } only)
                    option.Teksti = only[0].Text;
                return option;
            }

            option.Liite = InAttachment();
            if (!match.Groups["n"].Success && option.Liite?.Maara > 1)
                option.Liite = null;

            if (match.Groups["v"].Success)
                fromDissent = fromDissent.Where(d => d.Dissent == int.Parse(match.Groups["v"].Value)).ToList();
            else if (!match.Groups["dissent"].Success && context.OtherStatements.Any(o => SameMember(o, owner)))
                fromDissent.Clear();

            if (match.Groups["n"].Success)
            {
                if (!int.TryParse(match.Groups["n"].Value, out var n))
                    return option;

                // Two of the same number from the same member is a list this does not
                // understand, and neither text is used.
                var numbered = context.Numbered.Where(p => p.Number == n && SameMember(p.Owner, owner)).ToList();
                if (numbered.Count == 1)
                {
                    option.Kohta = numbered[0].Context;
                    option.Teksti = numbered[0].Text;
                    option.Liite = null;
                }
                // "Tiina Elon ehdotus 2", where she took over a dissent's statements: its
                // statement 2. Only when that is the one thing she took over, so the numbering
                // cannot be hers across two sources.
                else if (numbered.Count == 0 && fromDissent.Count == 1 && !(n > fromDissent[0].Count))
                {
                    option.Viite = new MietintoViite
                    {
                        Vastalauseesta = true,
                        Vastalause = fromDissent[0].Dissent,
                        Lausuma = n,
                        Maara = fromDissent[0].Count,
                    };
                }
                return option;
            }

            var candidates = context.Described.Where(d => SameMember(d.Owner, owner)).ToList();
            if (candidates.Count == 1)
            {
                option.Teksti = candidates[0].Text;
                option.Liite = null;

                // "Lakiehdotukset hyväksytään vastalauseen 1 mukaisina", on a vote about one
                // section: the dissent's wording of that section is what Ei would have adopted.
                // The sentence stays as the text until the report confirms the section.
                if (section is { } s && AdoptDissent.Match(candidates[0].Text) is { Success: true } adopt)
                {
                    option.Viite = new MietintoViite
                    {
                        Vastalauseesta = true,
                        Vastalause = adopt.Groups["v"].Success ? int.Parse(adopt.Groups["v"].Value) : null,
                        Laki = s.Law,
                        Pykala = s.Section,
                    };
                }
                return option;
            }

            // "Saara Hyrkön ehdotus" with no number, in an item whose list holds exactly one
            // proposal of hers. More than one and the vote does not say which, so none is used.
            var listed = context.Numbered.Where(p => SameMember(p.Owner, owner)).ToList();
            if (candidates.Count == 0 && listed.Count == 1)
            {
                option.Kohta = listed[0].Context;
                option.Teksti = listed[0].Text;
            }
            // "Hannu Hoskosen ehdotus", who took over a dissent's one statement.
            else if (candidates.Count == 0 && listed.Count == 0 && fromDissent.Count == 1 && fromDissent[0].Count == 1)
            {
                option.Viite = new MietintoViite
                {
                    Vastalauseesta = true,
                    Vastalause = fromDissent[0].Dissent,
                    Lausuma = 1,
                    Maara = 1,
                };
            }
            // Only that it is a motion of no confidence, and in whom: its wording is in the
            // attachment, when there is one. So it comes last, behind any place that states the
            // wording.
            else if (candidates.Count == 0 && listed.Count == 0 && fromDissent.Count == 0
                     && context.NoConfidence.Where(c => SameMember(c.Owner, owner)).Select(c => c.Text).Distinct().ToList() is { Count: 1 } motion)
            {
                option.Teksti = motion[0];
                if (context.Attachment is { } a)
                {
                    var proposer = context.NoConfidence.First(c => SameMember(c.Owner, owner)).Owner;
                    option.Liite = new LiiteViite { Edktunnus = a.Id, Nimi = a.Name, Tekija = proposer, Numero = 1, Maara = 1 };
                }
            }

            // What the minutes or the committee's report has comes before the attachment.
            if (candidates.Count > 0 || listed.Count > 0 || option.Viite != null)
                option.Liite = null;

            return option;
        }

        // The sides within a side, each in the form a single one takes. Empty unless every one
        // of them reads as a member's proposal.
        private static IReadOnlyList<string> Parts(string label)
        {
            var shared = SharedNoun.Match(label);
            var parts = SideBreak.Split(shared.Success ? label[..shared.Index] : label)
                .Select(p => shared.Success ? $"{p} {shared.Groups["noun"].Value}s" : p)
                .ToList();
            return parts.Count > 1 && parts.All(p => OwnedSide.IsMatch(p)) ? parts : Array.Empty<string>();
        }

        private static IReadOnlyList<NumberedProposal> NumberedProposals(IEnumerable<string> paragraphs)
        {
            var proposals = new List<NumberedProposal>();
            foreach (var paragraph in paragraphs)
            {
                if (!paragraph.Contains("kannattamana"))
                    continue;

                Match match;
                try
                {
                    match = NumberedLine.Match(paragraph);
                }
                catch (RegexMatchTimeoutException)
                {
                    continue;
                }
                if (!match.Success || !int.TryParse(match.Groups["n"].Value, out var n))
                    continue;

                proposals.Add(new NumberedProposal(
                    n,
                    match.Groups["owner"].Value.Trim(),
                    match.Groups["context"].Value.Trim(),
                    match.Groups["text"].Value.Trim()));
            }
            return proposals;
        }

        // The proposals the debate produced: those described in words, and statements taken
        // over from a dissenting opinion.
        private static ItemContext DebateProposals(IEnumerable<string> paragraphs)
        {
            var otherStatements = new List<string>();
            var handedOut = new List<(string, int)>();
            var noConfidence = new List<(string, string)>();
            var described = new List<(string, string)>();
            var dissents = new List<DissentProposal>();
            foreach (var paragraph in paragraphs)
            {
                try
                {
                    foreach (Match sentence in ProposalSentence.Matches(paragraph))
                    {
                        foreach (var clause in Clauses(sentence.Groups["body"].Value))
                        {
                            // One member's clause has one seconder. Two means the split missed
                            // a join this does not know, and reading on would hand one member's
                            // proposal to the other — so the clause is not read at all.
                            if (Regex.Matches(clause, @"\bkannattamana\b").Count != 1)
                                continue;

                            if (DescribedClause.Match(clause.Trim()) is { Success: true } d)
                            {
                                // "että lakiehdotus hylätään." — the clause itself, without the
                                // "että" that only made it subordinate in the minutes' sentence.
                                var text = d.Groups["text"].Value.Trim().TrimEnd('.') + ".";

                                // Whether to reject a law is put as "hyväksyminen ”jaa”,
                                // hylkääminen ”ei”" and never under the proposer's name. A side
                                // that names them is a vote on something else they proposed.
                                if (RejectsLaw.IsMatch(text))
                                    continue;
                                described.Add((d.Groups["owner"].Value.Trim(), Capitalise(text)));
                            }
                            else if (DissentClause.Match(clause.Trim()) is { Success: true } v
                                     && (v.Groups["all"].Success || Count(v.Groups["k"]) != null))
                            {
                                var owner = v.Groups["owner"].Value.Trim();
                                dissents.Add(new DissentProposal(
                                    owner,
                                    v.Groups["v"].Success ? int.Parse(v.Groups["v"].Value) : null,
                                    v.Groups["all"].Success ? null : Count(v.Groups["k"])));
                                if (v.Groups["more"].Success)
                                {
                                    otherStatements.Add(owner);
                                    if (HandedOut.Match(v.Groups["more"].Value) is { Success: true } more && Count(more.Groups["k"]) is int extra)
                                        handedOut.Add((owner, extra));
                                }
                            }
                            else if (NoConfidenceClause.Match(clause.Trim()) is { Success: true } c)
                            {
                                noConfidence.Add((c.Groups["owner"].Value.Trim(), $"Ehdotus {c.Groups["what"].Value.Trim()}."));
                            }
                            else if (OtherStatements.Match(clause.Trim()) is { Success: true } o)
                            {
                                var owner = o.Groups["owner"].Value.Trim();
                                otherStatements.Add(owner);
                                if (HandedOut.Match(clause.Trim()) is { Success: true } h && Count(h.Groups["k"]) is int count)
                                    handedOut.Add((owner, count));
                            }
                        }
                    }

                    foreach (Match together in NoConfidenceTogether.Matches(paragraph))
                    {
                        foreach (var pair in NextProposer.Split(together.Groups["who"].Value))
                        {
                            if (ProposerAndSeconder.Match(pair.Trim()) is { Success: true } p)
                                noConfidence.Add((p.Groups["owner"].Value, $"Ehdotus {together.Groups["what"].Value.Trim()}."));
                        }
                    }
                }
                catch (RegexMatchTimeoutException)
                {
                    continue;
                }
            }
            return new ItemContext(Array.Empty<NumberedProposal>(), described, dissents, otherStatements, handedOut, noConfidence);
        }

        // The clauses of a proposal sentence, each as "X on Y:n kannattamana ehdottanut/tehnyt …".
        private static IEnumerable<string> Clauses(string body)
        {
            if (VerbFirst.Match(body) is not { Success: true } start)
                return ClauseBreak.Split(body);

            var clauses = new List<string>();
            string? verb = null;
            foreach (var part in VerbFirstBreak.Split(body[start.Length..]))
            {
                var match = VerbFirstClause.Match(part);
                var names = ProposerAndSeconder.Match(match.Groups["who"].Value);
                // Reading on past a clause this does not follow could attach the wrong verb.
                if (!match.Success || !names.Success)
                    break;
                if (match.Groups["verb"].Success)
                    verb = match.Groups["verb"].Value;
                else if (verb != "tehnyt")
                    break;

                clauses.Add($"{names.Groups["owner"].Value} on {names.Groups["seconder"].Value} kannattamana {verb} {match.Groups["what"].Value}");
            }
            return clauses;
        }

        // "neljä" → 4; an absent count is the singular form, one statement. Anything else is a
        // count this does not read, and the clause is left alone.
        private static int? Count(Group count)
        {
            if (!count.Success)
                return 1;
            if (int.TryParse(count.Value, out var n))
                return n;
            var index = Array.IndexOf(Counts, count.Value.ToLowerInvariant());
            return index > 0 ? index : null;
        }

        // Whether "Hanna Sarkkinen" (as listed) is the member in "Hanna Sarkkisen" (as the vote
        // names them). Finnish inflects the surname's stem — Sarkkinen, Sarkkisen; Hyrkkö,
        // Hyrkön — so the first names must agree exactly and the surname must share all but its
        // last few letters with the inflected form.
        internal static bool SameMember(string nominative, string genitive)
        {
            var a = nominative.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var b = genitive.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (a.Length < 2 || a.Length != b.Length)
                return false;

            for (var i = 0; i < a.Length - 1; i++)
            {
                if (!string.Equals(a[i], b[i], StringComparison.OrdinalIgnoreCase))
                    return false;
            }

            return SameSurname(nominative, genitive);
        }

        private static bool SameSurname(string nominative, string genitive)
        {
            var surname = nominative.Split(' ')[^1];
            var inflected = genitive.Split(' ')[^1];
            var stem = Math.Max(3, surname.Length - 3);
            return inflected.Length >= stem
                && string.Compare(surname, 0, inflected, 0, stem, StringComparison.OrdinalIgnoreCase) == 0;
        }

        private static string? Attribute(XElement element, string localName) =>
            element.Attributes().FirstOrDefault(a => a.Name.LocalName == localName)?.Value;

        private static string NodeText(XNode node) => node switch
        {
            XText text => text.Value,
            XElement element => element.Value,
            _ => "",
        };

        private static string Text(XElement? element) => element == null ? "" : Collapse(element.Value);

        private static string Collapse(string text) => Whitespace.Replace(text, " ").Trim();

        private static string Capitalise(string text) =>
            text.Length == 0 ? text : char.ToUpperInvariant(text[0]) + text[1..];

        private sealed record NumberedProposal(int Number, string Owner, string Context, string Text);

        // A member's statements taken over from dissent Dissent (null: "vastalauseen mukaiset",
        // the report's only one), Count of them (null: all it has).
        private sealed record DissentProposal(string Owner, int? Dissent, int? Count);

        // What one item of the minutes says about the proposals voted on in it.
        private sealed record ItemContext(
            IReadOnlyList<NumberedProposal> Numbered,
            IReadOnlyList<(string Owner, string Text)> Described,
            IReadOnlyList<DissentProposal> Dissents,
            IReadOnlyList<string> OtherStatements,
            IReadOnlyList<(string Owner, int Count)> HandedOut,
            IReadOnlyList<(string Owner, string Text)> NoConfidence)
        {
            // The attachment to the item, when it has exactly one.
            public (string Id, string Name)? Attachment { get; init; }

            public IEnumerable<string> Proposers =>
                Numbered.Select(p => p.Owner)
                    .Concat(Described.Select(p => p.Owner))
                    .Concat(Dissents.Select(p => p.Owner))
                    .Concat(OtherStatements)
                    .Concat(NoConfidence.Select(p => p.Owner));
        }
    }

    // One vote as the minutes record it.
    public sealed class PoytakirjaAanestys
    {
        public int Valtiopaivavuosi { get; set; }
        public int Istuntonumero { get; set; }
        public int Aanestysnumero { get; set; }

        // "Mietintö ”jaa”, Hanna Sarkkisen ehdotus 2 ”ei”." — verbatim.
        public string Asettelu { get; set; } = "";

        // "Eduskunta hyväksyi mietinnön." or "Tässä äänestyksessä voitti …". Empty when the
        // minutes state no decision beside the vote, which is usual after an accept-or-reject
        // vote: the decision is then the vote itself.
        public string Tulos { get; set; } = "";

        // Null when the setup does not mark both sides in so many words.
        public PoytakirjaVaihtoehto? Jaa { get; set; }
        public PoytakirjaVaihtoehto? Ei { get; set; }

        // The committee report the vote's item is decided on, "HaVM 28/2025 vp"; empty when the
        // item names none. Where the texts behind a side's Viite are.
        public string Mietinto { get; set; } = "";

        // "2026-108-5", the identifier the division payloads carry.
        public string AanestysTunnus => $"{Valtiopaivavuosi}-{Istuntonumero}-{Aanestysnumero}";
    }

    // One side of a vote.
    public sealed class PoytakirjaVaihtoehto
    {
        // As the setup names it: "Mietintö", "Hanna Sarkkisen ehdotus 2".
        public string Nimi { get; set; } = "";

        // Where in the matter the proposal applies, when the minutes say: a budget item
        // ("30.20.20") or "yleisperustelut".
        public string Kohta
        {
            get => Osat.Count == 0 ? _kohta : JoinedContext();
            set => _kohta = value;
        }

        // The proposal's own text, when the same item of the minutes states it. Empty otherwise
        // — a committee's side, or a proposal made in an attachment or a dissenting opinion.
        public string Teksti
        {
            get => Osat.Count == 0 ? _teksti : JoinedText();
            set => _teksti = value;
        }

        // The proposals a side consists of, when it names several members' at once: "Saara
        // Hyrkön ehdotus 9 ja Hanna Sarkkisen ehdotus 10". Empty for an ordinary side. The
        // side's text is then theirs — one text when they say the same, otherwise one to a
        // line under its proposer's name — and nothing at all while any of them is missing,
        // since half of what Ei stood for would read as the whole.
        public IReadOnlyList<PoytakirjaVaihtoehto> Osat { get; set; } = Array.Empty<PoytakirjaVaihtoehto>();

        // Whether a committee report could fill in this side.
        public bool ViittaaMietintoon => Viite != null || Osat.Any(o => o.Viite != null);

        // Where in the committee report the side's text is, when the minutes only refer to it:
        // "Mietinnön lausumaehdotus 1", a dissent's statements, or a section. Mietinto.Resolve
        // turns it into Teksti.
        public MietintoViite? Viite { get; set; }

        // Where among the attachments to the minutes the side's text is, when the member handed
        // it out in the chamber. PoytakirjanLiite.Resolve turns it into Teksti.
        public LiiteViite? Liite { get; set; }

        // The attachments that could fill in this side.
        public IEnumerable<string> Liitteet =>
            Osat.SelectMany(o => o.Liitteet).Concat(Liite == null ? Array.Empty<string>() : new[] { Liite.Edktunnus }).Distinct();

        private string _kohta = "";
        private string _teksti = "";

        private bool SameText => Osat.Select(o => o.Teksti).Distinct().Count() == 1;

        private string JoinedContext() =>
            SameText ? string.Join("; ", Osat.Select(o => o.Kohta).Where(k => k.Length > 0).Distinct()) : "";

        private string JoinedText()
        {
            if (Osat.Any(o => o.Teksti.Length == 0))
                return "";
            return SameText
                ? Osat[0].Teksti
                : string.Join("\n", Osat.Select(o => o.Kohta.Length > 0
                    ? $"{o.Nimi} ({o.Kohta}): {o.Teksti}"
                    : $"{o.Nimi}: {o.Teksti}"));
        }
    }
}
