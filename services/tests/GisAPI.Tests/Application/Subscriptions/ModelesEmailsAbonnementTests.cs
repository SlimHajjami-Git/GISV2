using System.Net;
using System.Text.RegularExpressions;
using FluentAssertions;
using GisAPI.Application.Common;
using Xunit;
using R = GisAPI.Application.Common.SubscriptionReminders;
using T = GisAPI.Application.Common.SubscriptionEmailTemplates;

namespace GisAPI.Tests.Application.Subscriptions;

/// <summary>Les 15 modèles d'e-mails GPA : contact exclusif, pied de page, expressions de temps justes.</summary>
public class ModelesEmailsAbonnementTests
{
    private static readonly TimeZoneInfo Tunis = TimeZoneInfo.FindSystemTimeZoneById("Africa/Tunis");
    private static readonly DateTime Echeance = new(2027, 1, 6, 14, 0, 0, DateTimeKind.Utc);

    private static SubscriptionEmail Relance(string kind, int jour, bool essai, string? prix = "3 €", int? grace = null, string prenom = "Sami") =>
        T.Reminder(new R.DueStep(kind, Echeance, essai, R.DeletionAt(Echeance, essai), grace),
            new T.ReminderContext(prenom, Echeance.AddDays(jour), Tunis, "https://calypso.test", prix));

    private static SubscriptionEmail Confirmation(string societe = "Transports Ben Ali") => T.PaymentConfirmed(new T.PaymentContext(
        "Sami", Tunis, "https://calypso.test", societe, "yearly", 4, Echeance, Echeance.AddYears(1), "144 €"));

    public static TheoryData<string, int, bool> Relances => new()
    {
        { R.TrialEndsSoon, -1, true }, { R.TrialEnded, 0, true }, { R.TrialFollowUp1, 7, true },
        { R.TrialFollowUp2, 21, true }, { R.TrialLastNotice, 27, true },
        { R.RenewalIn7Days, -7, false }, { R.RenewalTomorrow, -1, false }, { R.Expired, 0, false }, { R.Suspended, 7, false },
        { R.FollowUp1, 15, false }, { R.FollowUp2, 30, false }, { R.FollowUp3, 60, false }, { R.LastNotice, 83, false },
    };

    private static void Conforme(SubscriptionEmail mail)
    {
        var texte = WebUtility.HtmlDecode(Regex.Replace(mail.Html, "<[^>]+>", " "));
        texte.Should().Contain("Bonjour Sami,").And.Contain("L'équipe Calypso");
        texte.Should().Contain("Merci de ne pas répondre à cet e-mail : il s'agit d'un message automatique envoyé depuis "
            + "info@belive-calypso.com, une adresse qui ne reçoit pas de messages. Pour toute demande, contactez exclusivement contact@belive-calypso.com.");
        Regex.Matches(texte, @"[\w.]+@[\w.-]+\w").Select(m => m.Value).Distinct()
            .Should().BeEquivalentTo("info@belive-calypso.com", "contact@belive-calypso.com");
        // Belive n'apparaît que dans les deux adresses ; ni téléphone, ni messagerie instantanée.
        texte.Replace("belive-calypso.com", "").Should().NotContainEquivalentOf("belive").And.NotContainEquivalentOf("whatsapp").And.NotContain("+216");
        mail.Html.Should().NotContain("{{").And.NotContain("**");
        Regex.Matches(mail.Html, "<a href=").Should().HaveCount(1);
    }

    [Theory]
    [MemberData(nameof(Relances))]
    public void Chaque_relance_a_le_pied_de_page_le_contact_exclusif_et_le_bouton_Abonnement(string kind, int jour, bool essai)
    {
        var mail = Relance(kind, jour, essai, grace: 7);
        Conforme(mail);
        mail.Html.Should().Contain("href=\"https://calypso.test/subscription\"");
    }

    [Fact]
    public void Les_deux_messages_de_paiement_aussi()
    {
        Conforme(Confirmation());
        WebUtility.HtmlDecode(Confirmation().Html).Should().Contain("Vous trouverez votre reçu en pièce jointe.");
        Conforme(T.PaymentRefused("Sami", "https://calypso.test/"));
        T.PaymentRefused("Sami", "https://calypso.test/").Subject.Should().Be("Calypso – Votre paiement n'a pas abouti");
    }

    [Theory]
    [InlineData(-1, "demain")]
    [InlineData(-5, "dans 5 jours")]   // rappel avancé au mardi précédent
    public void L_objet_dit_le_vrai_nombre_de_jours_a_l_envoi(int jour, string quand)
    {
        Relance(R.TrialEndsSoon, jour, true).Subject.Should().Be($"Votre essai Calypso se termine {quand}. Continuez à maîtriser votre flotte !");
        Relance(R.RenewalTomorrow, jour, false).Subject.Should().Be($"Calypso GPA – Votre abonnement arrive à échéance {quand}");
    }

    [Fact]
    public void Dernier_rappel_le_compte_a_rebours_suit_la_date_d_envoi()
    {
        Relance(R.TrialLastNotice, 27, true).Subject.Should().EndWith("expire dans 3 jours");
        var avance = Relance(R.TrialLastNotice, 23, true);
        avance.Subject.Should().EndWith("expire dans 7 jours");
        avance.Html.Should().Contain("Il vous reste 7 jours").And.Contain("5 f&#233;vrier 2027");
    }

    [Fact]
    public void Avis_d_echeance_tardif_annonce_la_grace_restante_et_la_date_pas_sept_jours()
    {
        Relance(R.Expired, 0, false, grace: 7).Html.Should().Contain("ce jour").And.Contain("7 jours suppl&#233;mentaires");
        var tardif = Relance(R.Expired, 3, false, grace: 4).Html;
        tardif.Should().Contain("le 6 janvier 2027").And.Contain("encore 4 jours").And.Contain("13 janvier 2027")
            .And.NotContain("ce jour").And.NotContain("7 jours");
    }

    [Fact]
    public void Prix_d_appel_dans_la_devise_du_client_ou_absent_s_il_n_est_pas_connu()
    {
        Relance(R.TrialEnded, 0, true, T.Money(9.5m, "TND")).Html.Should().Contain("9,50 TND par v&#233;hicule");
        Relance(R.TrialEnded, 0, true, null).Html.Should().NotContain("par v&#233;hicule et par mois");
        T.Money(3m, "EUR").Should().Be("3 €");
    }

    [Fact]
    public void Un_nom_de_societe_ou_de_personne_n_injecte_pas_de_HTML()
    {
        Confirmation("<img src=x>").Html.Should().NotContain("<img").And.Contain("&lt;img");
        Relance(R.TrialEnded, 0, true, prenom: "<b>x</b>").Html.Should().NotContain("<b>x");
    }

    [Fact]
    public void La_confirmation_recapitule_l_abonnement()
    {
        var texte = WebUtility.HtmlDecode(Confirmation().Html);
        texte.Should().Contain("Société : Transports Ben Ali").And.Contain("Formule : annuelle").And.Contain("Nombre de véhicules : 4")
            .And.Contain("Date de début : 6 janvier 2027").And.Contain("Date d'expiration : 6 janvier 2028").And.Contain("Montant réglé : 144 €");
    }
}
