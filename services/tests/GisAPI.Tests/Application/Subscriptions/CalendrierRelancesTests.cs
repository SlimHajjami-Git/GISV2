using FluentAssertions;
using GisAPI.Application.Common;
using GisAPI.Domain.Entities;
using Xunit;
using R = GisAPI.Application.Common.SubscriptionReminders;

namespace GisAPI.Tests.Application.Subscriptions;

/// <summary>
/// Calendrier des relances GPA (document validé, règles 1 à 14, 16 et 17) : quel message part, quel
/// jour, à quelle heure du client. Chaque parcours est rejoué heure par heure.
/// </summary>
public class CalendrierRelancesTests
{
    private static readonly SubscriptionLifecycleOptions Options = new();

    /// <summary>Échéances à 14 h UTC, soit 15 h à Tunis : l'événement tombe après l'heure d'envoi (9 h).</summary>
    private static DateTime Utc(int y, int m, int d, int h = 14) => new(y, m, d, h, 0, 0, DateTimeKind.Utc);

    private static Societe Client(DateTime echeance, bool essai, string code = "plan-basique", string fuseau = "Africa/Tunis") => new()
    {
        Id = 30, Name = "Client GPA", IsActive = true, SubscriptionStatus = "active", AutoSuspendEnabled = true,
        SubscriptionType = new SubscriptionType { Id = 3, Code = code }, SubscriptionTypeId = 3,
        SubscriptionExpiresAt = echeance,
        SubscriptionStartedAt = echeance.AddDays(essai ? -7 : -365),
        LastPaymentAt = essai ? null : echeance.AddDays(-365),
        Settings = new SocieteSettings { Timezone = fuseau }
    };

    /// <summary>Premier envoi possible de chaque étape, à l'heure du client : « étape → jour heure ».</summary>
    private static List<(string Kind, string Quand)> Parcours(Societe s, int joursAvant, int joursApres)
    {
        var zone = R.ZoneOf(s);
        var vus = new List<(string, string)>();
        for (var t = s.SubscriptionExpiresAt!.Value.AddDays(-joursAvant); t < s.SubscriptionExpiresAt.Value.AddDays(joursApres); t = t.AddMinutes(30))
            if (R.InSendingWindow(t, zone, Options) && R.Due(s, t, Options, TimeZoneInfo.Utc) is { } d && vus.All(v => v.Item1 != d.Kind))
                vus.Add((d.Kind, TimeZoneInfo.ConvertTimeFromUtc(t, zone).ToString("dd/MM HH:mm")));
        return vus;
    }

    [Fact]
    public void Essai_en_semaine_les_cinq_messages_a_leur_date_et_rien_apres_la_suppression() =>
        Parcours(Client(Utc(2027, 1, 6), essai: true), 7, 120).Should().Equal(    // mercredi 6 janvier 2027
            (R.TrialEndsSoon, "05/01 09:00"),
            (R.TrialEnded, "06/01 15:00"),          // la suspension a lieu à 15 h : jamais annoncée avant
            (R.TrialFollowUp1, "13/01 09:00"),
            (R.TrialFollowUp2, "27/01 09:00"),
            (R.TrialLastNotice, "02/02 09:00"));

    [Fact]
    public void Abonnement_paye_en_semaine_les_huit_messages_a_leur_date() =>
        Parcours(Client(Utc(2027, 1, 6), essai: false), 40, 200).Should().Equal(
            (R.RenewalIn7Days, "30/12 09:00"),
            (R.RenewalTomorrow, "05/01 09:00"),
            (R.Expired, "06/01 15:00"),
            (R.Suspended, "13/01 15:00"),
            (R.FollowUp1, "21/01 09:00"),
            (R.FollowUp2, "05/02 09:00"),
            (R.FollowUp3, "09/03 09:00"),           // J+60 = dimanche 7 mars → mardi suivant
            (R.LastNotice, "30/03 09:00"));

    [Fact]
    public void Echeance_le_week_end_rappel_au_mardi_precedent_avis_au_mardi_suivant() =>
        // Dimanche 17 janvier 2027. J-7 = dimanche 10 → mardi 5 ; J-1 = samedi 16 → mardi 12 ; J → mardi 19.
        Parcours(Client(Utc(2027, 1, 17), essai: false), 20, 9).Should().Equal(
            (R.RenewalIn7Days, "05/01 09:00"),
            (R.RenewalTomorrow, "12/01 09:00"),
            (R.Expired, "19/01 09:00"),
            (R.Suspended, "26/01 09:00"));

    [Fact]
    public void Essai_fini_un_dimanche_J21_et_dernier_rappel_le_meme_mardi_seul_le_dernier_rappel_part()
    {
        // J+21 = dimanche 31/01 → mardi 02/02 ; J+27 = samedi 06/02 → mardi 02/02 aussi.
        var parcours = Parcours(Client(Utc(2027, 1, 10), essai: true), 7, 40);
        parcours.Should().Contain((R.TrialLastNotice, "02/02 09:00"));
        parcours.Select(p => p.Kind).Should().NotContain(R.TrialFollowUp2);
    }

    [Fact]
    public void L_heure_d_envoi_est_celle_du_client()
    {
        var s = Client(Utc(2027, 1, 6), essai: false, fuseau: "America/Toronto");
        Parcours(s, 40, 0).First().Should().Be((R.RenewalIn7Days, "30/12 09:00"));
    }

    [Theory]
    [InlineData(4, 9, true)]     // lundi
    [InlineData(8, 17, true)]    // vendredi
    [InlineData(8, 8, false)]
    [InlineData(8, 18, false)]
    [InlineData(9, 10, false)]   // samedi
    [InlineData(10, 10, false)]  // dimanche
    public void Jamais_la_nuit_ni_le_week_end(int jour, int heureLocale, bool permis) =>
        R.InSendingWindow(Utc(2027, 1, jour, heureLocale - 1), R.ZoneOf(Client(Utc(2027, 1, 6), true)), Options).Should().Be(permis);

    [Fact]
    public void Apres_une_longue_panne_seule_l_etape_courante_part_les_anciennes_sont_perimees()
    {
        var s = Client(Utc(2027, 1, 6), essai: false);
        R.Due(s, Utc(2027, 2, 1), Options, TimeZoneInfo.Utc)!.Kind.Should().Be(R.FollowUp1);
        R.Due(s, Utc(2027, 1, 8), Options, TimeZoneInfo.Utc)!.Kind.Should().Be(R.Expired);
    }

    [Fact]
    public void Hors_perimetre_rien_ne_part()
    {
        var t = Utc(2027, 1, 7);
        R.Due(Client(Utc(2027, 1, 6), false, code: "plan-standard"), t, Options, TimeZoneInfo.Utc).Should().BeNull("client GPS");
        var demo = Client(Utc(2027, 1, 6), false); demo.AutoSuspendEnabled = false;
        R.Due(demo, t, Options, TimeZoneInfo.Utc).Should().BeNull("compte de démonstration");
        var suspendu = Client(Utc(2027, 1, 6), false); suspendu.SubscriptionStatus = "suspended";
        R.Due(suspendu, t, Options, TimeZoneInfo.Utc).Should().BeNull("suspendu par Belive");
    }

    [Fact]
    public void Restitution_en_cours_aucun_message_n_annonce_la_suppression_puis_le_cycle_reprend()
    {
        var s = Client(Utc(2027, 1, 6), essai: true);
        s.DataRestitutionRequestedAt = Utc(2027, 1, 12);
        R.Due(s, Utc(2027, 2, 2), Options, TimeZoneInfo.Utc).Should().BeNull();
        s.DataRestitutionClosedAt = Utc(2027, 1, 30);
        R.Due(s, Utc(2027, 2, 2), Options, TimeZoneInfo.Utc)!.Kind.Should().Be(R.TrialLastNotice);
    }

    [Fact]
    public void La_suppression_est_a_J30_apres_un_essai_et_J90_apres_un_abonnement()
    {
        SubscriptionDataRetention.IsDue(Client(Utc(2027, 1, 6), true), Utc(2027, 2, 5, 13)).Should().BeFalse();
        SubscriptionDataRetention.IsDue(Client(Utc(2027, 1, 6), true), Utc(2027, 2, 5, 14)).Should().BeTrue();
        SubscriptionDataRetention.IsDue(Client(Utc(2027, 1, 6), false), Utc(2027, 4, 6, 13)).Should().BeFalse();
        SubscriptionDataRetention.IsDue(Client(Utc(2027, 1, 6), false), Utc(2027, 4, 6, 14)).Should().BeTrue();
    }

    [Fact]
    public void Jamais_de_suppression_hors_GPA_ni_pendant_une_restitution_ni_deux_fois()
    {
        var t = Utc(2028, 1, 1);
        SubscriptionDataRetention.IsDue(Client(Utc(2027, 1, 6), false, code: "plan-standard"), t).Should().BeFalse();
        var demo = Client(Utc(2027, 1, 6), true); demo.AutoSuspendEnabled = false;
        SubscriptionDataRetention.IsDue(demo, t).Should().BeFalse();
        var suspendu = Client(Utc(2027, 1, 6), true); suspendu.SubscriptionStatus = "suspended";
        SubscriptionDataRetention.IsDue(suspendu, t).Should().BeFalse();
        var restitution = Client(Utc(2027, 1, 6), true); restitution.DataRestitutionRequestedAt = Utc(2027, 1, 20);
        SubscriptionDataRetention.IsDue(restitution, t).Should().BeFalse();
        var deja = Client(Utc(2027, 1, 6), true); deja.DataPurgedAt = Utc(2027, 2, 6);
        SubscriptionDataRetention.IsDue(deja, t).Should().BeFalse();
    }
}
