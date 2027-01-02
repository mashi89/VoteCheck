using System.Collections.Generic;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;
using VoteCheck.Core.Models;

namespace VoteCheck.Core.Tests
{
    // Attachments to the minutes, line by line as upstream lays them out. The PDFs themselves
    // are over a megabyte each and name the clerk who made them, so none is kept here.
    [TestClass]
    public class PoytakirjanLiiteTests
    {
        private static PoytakirjanLiite Attachment(params string[] lines) => PoytakirjanLiite.Parse(lines);

        private static PoytakirjaAanestys Vote(string setup, string paragraph, string attachments =
            """<KohtaAsiakirja hyperlinkkiKoodi="EDK-1"><AsiakirjatyyppiNimi>Pöytäkirjan liite</AsiakirjatyyppiNimi><TarkenneTeksti>Liite 5A</TarkenneTeksti></KohtaAsiakirja>""") =>
            Poytakirja.Parse("EDK", $"""
                <Poytakirja><Asiakohta>{attachments}<KappaleKooste>{paragraph}</KappaleKooste>
                <AanestysKappaleKooste>{setup}<AanestysViite valtiopaivavuosiNroTeksti="2026" kokousNroTeksti="1" aanestysNroTeksti="1"/><AanestysTulos/></AanestysKappaleKooste>
                </Asiakohta></Poytakirja>
                """).Aanestykset.Single();

        // PTK 71/2026 vp Liite 5A, shortened.
        private static readonly string[] Hyrkko =
        {
            "PTK 71/2026 vp Liite 5A", "fPöytäkirja", "/",
            "5. Hallituksen esitys eduskunnalle laeiksi metsästyslain muuttami-", "sesta", "HE 108/2026 vp",
            "Lausumaehdotukset",
            "Saara Hyrkkö (vihr) Hanna Sarkkisen (vas) kannattamana:",
            "\"1. Eduskunta edellyttää, että hallitus vähentää satovahinkoja uskotta-", "vasti.",
            "2", "PTK 71/2026 vp Liite 5A",
            "2. Eduskunta edellyttää, että laki valmistellaan uudelleen.\"", "— ———",
        };

        [TestMethod]
        public void HandedOutStatements_AreReadUnderTheirProposer()
        {
            var proposal = Attachment(Hyrkko).Ehdotukset.Single();

            Assert.AreEqual("Saara Hyrkkö", proposal.Tekija);
            CollectionAssert.AreEqual(new[]
            {
                "Eduskunta edellyttää, että hallitus vähentää satovahinkoja uskottavasti.",
                "Eduskunta edellyttää, että laki valmistellaan uudelleen.",
            }, proposal.Tekstit.ToArray());
        }

        [TestMethod]
        public void DividedWords_AreJoinedAndRealHyphensKept()
        {
            var text = Attachment("Lausumaehdotus", "Tiina Elo (vihr) Mai Kivelän (vas) kannattamana:",
                "\"Eduskunta edellyttää laa-", "ja-alaista maahanmuutto-", "ja turvapaikkapolitiikkaa sekä EU-", "maiden yhteistyötä.\"").Ehdotukset.Single().Tekstit.Single();

            Assert.AreEqual("Eduskunta edellyttää laaja-alaista maahanmuutto- ja turvapaikkapolitiikkaa sekä EU-maiden yhteistyötä.", text);
        }

        [TestMethod]
        public void ProposerLines_AreReadInTheirOlderFormsToo()
        {
            // PTK 19/2023 vp Liite 3A, PTK 63/2024 vp Liite 3A and PTK 23/2023 vp Liite 3A.
            var attachment = Attachment("Epäluottamusehdotukset",
                "Sofia Virta /vihr Atte Harjanteen /vihr kannattamana:", "\"Hallitus ei nauti A.\"",
                "Maria Ohisalo (vihr) Pinja Perholehdon (sd):", "\"Hallitus ei nauti B.\"",
                "Fatim Diarra(vihr) Veronika Honkasalon (vas) kannattamana:", "\"Hallitus ei nauti C.\"");

            CollectionAssert.AreEqual(new[] { "Sofia Virta", "Maria Ohisalo", "Fatim Diarra" }, attachment.Ehdotukset.Select(e => e.Tekija).ToArray());
            Assert.AreEqual("Hallitus ei nauti B.", attachment.Ehdotukset[1].Tekstit.Single());
        }

        [TestMethod]
        public void WhatItDoesNotUnderstand_IsLeftOut()
        {
            Assert.AreEqual(0, Attachment("Muutosehdotus", "Li Andersson (vas) Laura Meriluodon (vas) kannattamana:", "18 §").Ehdotukset.Count, "drafted law");
            Assert.AreEqual(0, Attachment("Lausumaehdotus", "Jotakin muuta.", "Tiina Elo (vihr) Mai Kivelän (vas) kannattamana:", "\"A.\"").Ehdotukset.Count, "text before the proposer");
            Assert.AreEqual(0, Attachment("Lausumaehdotukset", "Tiina Elo (vihr) Mai Kivelän (vas) kannattamana:",
                "1. Eduskunta edellyttää A.", "3. Eduskunta edellyttää B.").Ehdotukset.Single().Tekstit.Count, "a skipped number");
            Assert.IsNull(PoytakirjanLiite.Parse(new byte[] { 1, 2, 3 }), "not a PDF");
        }

        [TestMethod]
        public void Pdf_IsReadLineByLine()
        {
            var builder = new PdfDocumentBuilder();
            var page = builder.AddPage(PageSize.A4);
            var font = builder.AddStandard14Font(Standard14Font.Helvetica);
            // The built-in font has no ä or ö to write.
            var y = 800;
            foreach (var line in new[] { "Lausumaehdotus", "Anna Kontula (vas) Veronika Honkasalon (vas) kannattamana:", "\"Eduskunta toteaa, ettei hallitus nauti sen luotta-", "musta.\"" })
                page.AddText(line, 11, new PdfPoint(50, y -= 20), font);

            Assert.AreEqual("Eduskunta toteaa, ettei hallitus nauti sen luottamusta.",
                PoytakirjanLiite.Parse(builder.Build())!.Ehdotukset.Single().Tekstit.Single());
        }

        [TestMethod]
        public void VoteOnAHandedOutStatement_GetsItsText()
        {
            const string Sentence = "Keskustelussa edustaja Saara Hyrkkö on edustaja Hanna Sarkkisen kannattamana tehnyt kaksi lausumaehdotusta, jotka on toimitettu edustajille. (Pöytäkirjan liite 5A)";
            var side = Vote("Mietintö ”jaa”, Saara Hyrkön ehdotus 2 ”ei”.", Sentence).Ei!;

            CollectionAssert.AreEqual(new[] { "EDK-1" }, side.Liitteet.ToArray());
            Assert.IsFalse(Attachment(Hyrkko).Resolve(side, "EDK-2"), "another attachment");
            Assert.IsTrue(Attachment(Hyrkko).Resolve(side, "EDK-1"));
            Assert.AreEqual("Eduskunta edellyttää, että laki valmistellaan uudelleen.", side.Teksti);
            Assert.AreEqual("Pöytäkirjan liite 5A", side.Kohta);

            // The minutes counted three, or the vote does not say which of the two.
            Assert.IsFalse(Attachment(Hyrkko).Resolve(Vote("Mietintö ”jaa”, Saara Hyrkön ehdotus 2 ”ei”.", Sentence.Replace("kaksi", "kolme")).Ei!, "EDK-1"));
            Assert.IsNull(Vote("Mietintö ”jaa”, Saara Hyrkön ehdotus ”ei”.", Sentence).Ei!.Liite);
            Assert.IsNull(Vote("Mietintö ”jaa”, Saara Hyrkön ehdotus 2 ”ei”.", Sentence, "").Ei!.Liite, "no attachment");
        }

        [TestMethod]
        public void DissentAndHandedOutStatements_AreToldApartByTheVote()
        {
            // 2026-71-19 to -23.
            const string Sentence = "Keskustelussa edustaja Saara Hyrkkö on edustaja Hanna Sarkkisen kannattamana tehnyt vastalauseen mukaiset kolme "
                + "lausumaehdotusta ja lisäksi kaksi lausumaehdotusta, jotka on toimitettu edustajille. (Pöytäkirjan liite 5A)";
            var dissent = Vote("Mietintö ”jaa”, Saara Hyrkön vastalauseen mukainen ehdotus 2 ”ei”.", Sentence).Ei!;
            var handed = Vote("Mietintö ”jaa”, Saara Hyrkön edustajille toimitettu ehdotus 2 ”ei”.", Sentence).Ei!;
            var unclear = Vote("Mietintö ”jaa”, Saara Hyrkön ehdotus 2 ”ei”.", Sentence).Ei!;

            Assert.IsTrue(dissent.Viite != null && dissent.Liite == null);
            Assert.IsTrue(handed.Viite == null && handed.Liite is { Numero: 2, Maara: 2 });
            Assert.IsTrue(unclear.Viite == null && unclear.Liite == null);
        }

        [TestMethod]
        public void MotionOfNoConfidence_KeepsTheMinutesWordsUntilTheAttachmentHasItsOwn()
        {
            var side = Vote("Luottamuslause ministeri Arto Satoselle ”jaa”, Matias Mäkysen ehdotus ”ei”.",
                "Keskustelussa edustaja Matias Mäkynen on edustaja Timo Furuholmin kannattamana tehnyt ehdotuksen epäluottamuslauseen antamisesta ministeri Arto Satoselle.").Ei!;

            Assert.IsFalse(Attachment(Hyrkko).Resolve(side, "EDK-1"));
            Assert.AreEqual("Ehdotus epäluottamuslauseen antamisesta ministeri Arto Satoselle.", side.Teksti);

            Assert.IsTrue(Attachment("Epäluottamusehdotus", "Matias Mäkynen (sd) Timo Furuholmin (vas) kannattamana:", "\"Ministeri Satonen ei nauti eduskunnan luottamusta.\"").Resolve(side, "EDK-1"));
            Assert.AreEqual("Ministeri Satonen ei nauti eduskunnan luottamusta.", side.Teksti);
        }

        [TestMethod]
        public void DescribedProposal_IsNotReplacedByAHandedOutStatement()
        {
            // The vote says only "ehdotus". The minutes state her one described proposal, and that
            // she also handed out a statement does not make the attachment's text the one voted on.
            var side = Vote("Mietintö ”jaa”, Tiina Elon ehdotus ”ei”.",
                "Keskustelussa edustaja Tiina Elo on edustaja Mai Kivelän kannattamana ehdottanut, että asia palautetaan valiokuntaan. "
                + "Keskustelussa edustaja Tiina Elo on edustaja Mai Kivelän kannattamana tehnyt lausumaehdotuksen, joka on toimitettu edustajille. (Pöytäkirjan liite 5A)").Ei!;

            Assert.AreEqual("Asia palautetaan valiokuntaan.", side.Teksti);
            Assert.IsNull(side.Liite);
            Assert.IsFalse(Attachment("Lausumaehdotus", "Tiina Elo (vihr) Mai Kivelän (vas) kannattamana:", "\"Eduskunta edellyttää A.\"").Resolve(side, "EDK-1"));
            Assert.AreEqual("Asia palautetaan valiokuntaan.", side.Teksti);
        }

        [TestMethod]
        [DataRow("Saara Hyrkön ehdotus 99999999999")]
        [DataRow("Saara Hyrkön edustajille toimitettu ehdotus 99999999999")]
        public void NumberTooLargeToRead_IsNotTakenForTheFirstStatement(string proposal)
        {
            var side = Vote($"Mietintö ”jaa”, {proposal} ”ei”.",
                "Keskustelussa edustaja Saara Hyrkkö on edustaja Hanna Sarkkisen kannattamana tehnyt kaksi lausumaehdotusta, jotka on toimitettu edustajille. (Pöytäkirjan liite 5A)").Ei!;

            Assert.IsNull(side.Liite);
            Assert.IsFalse(Attachment(Hyrkko).Resolve(side, "EDK-1"));
        }

        [TestMethod]
        public void LisaksiYleiskeskustelussa_IsRead()
        {
            // 2025-106-1: the second sentence was skipped for its small y.
            var side = Vote("Mietintö ”jaa”, Markus Lohen ehdotus ”ei”.",
                "Lisäksi yleiskeskustelussa edustaja Markus Lohi on edustaja Mika Lintilän kannattamana ehdottanut, että lakiehdotus hyväksytään vastalauseen 2 mukaisena.").Ei!;

            Assert.AreEqual("Lakiehdotus hyväksytään vastalauseen 2 mukaisena.", side.Teksti);
            Assert.IsNull(side.Liite);
        }
    }
}
