using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using GisAPI.Domain.Common;
using R = GisAPI.Application.Common.SubscriptionReminders;

namespace GisAPI.Application.Common;

/// <summary>Un message prêt à partir : objet, corps HTML, et texte court pour la cloche et le mobile.</summary>
public record SubscriptionEmail(string Subject, string Html, string BellMessage);

/// <summary>
/// Les 15 modèles d'e-mails validés de l'offre GPA (document du 29/12/2026). Textes repris mot pour
/// mot ; seules les expressions de temps (« demain », « 3 jours », « ce jour ») sont recalculées à la
/// date réelle d'envoi (règle n°16), et le prix d'appel est celui du plan, dans la devise du client.
///
/// <para>Règle n°15 : une seule adresse de contact, jamais de réponse à l'adresse d'envoi, signature
/// « L'équipe Calypso », aucune mention de Belive.</para>
/// </summary>
public static class SubscriptionEmailTemplates
{
    public const string SenderAddress = "info@belive-calypso.com";
    public const string ContactAddress = "contact@belive-calypso.com";
    public const string Footer =
        "Merci de ne pas répondre à cet e-mail : il s'agit d'un message automatique envoyé depuis " + SenderAddress
        + ", une adresse qui ne reçoit pas de messages. Pour toute demande, contactez exclusivement " + ContactAddress + ".";

    /// <summary>La même mention pour les e-mails de compte GPA (inscription, mot de passe), à placer en fin de message.</summary>
    public const string AccountFooterHtml =
        "<p style=\"font-size:11px;line-height:1.5;color:#64748b;margin:20px 0 0;border-top:1px solid #e2e8f0;padding-top:14px;\">" + Footer + "</p>";

    private static readonly CultureInfo Fr = CultureInfo.GetCultureInfo("fr-FR");

    /// <summary>Ce qu'une relance a besoin de savoir. Dates en UTC, lues dans <paramref name="Zone"/>.</summary>
    /// <param name="EntryPrice">Prix mensuel d'appel par véhicule déjà formaté (« 3 € ») ; null = phrase omise.</param>
    public record ReminderContext(string? FirstName, DateTime NowUtc, TimeZoneInfo Zone, string BaseUrl, string? EntryPrice);

    public record PaymentContext(
        string? FirstName, TimeZoneInfo Zone, string BaseUrl, string CompanyName, string BillingCycle,
        int VehicleCount, DateTime? StartsAtUtc, DateTime? ExpiresAtUtc, string Amount);

    // ── Relances ──

    public static SubscriptionEmail Reminder(R.DueStep step, ReminderContext c)
    {
        DateTime Local(DateTime utc) => TimeZoneInfo.ConvertTimeFromUtc(utc, c.Zone).Date;
        string Date(DateTime utc) => Local(utc).ToString("d MMMM yyyy", Fr);

        var today = Local(c.NowUtc);
        var expiry = Date(step.ExpiresAtUtc);
        var deletion = Date(step.DeletionAtUtc);
        var daysToExpiry = (Local(step.ExpiresAtUtc) - today).Days;
        var daysSince = -daysToExpiry;
        var daysToDeletion = (Local(step.DeletionAtUtc) - today).Days;

        var b = new Body(c.FirstName);
        switch (step.Kind)
        {
            case R.TrialEndsSoon:
            {
                var when = In(daysToExpiry);
                b.P("Vous avez découvert Calypso et ses fonctionnalités pour simplifier la gestion de votre parc automobile.")
                 .P($"**Votre période d'essai gratuit se termine {when}{(daysToExpiry > 1 ? $", le {expiry}" : "")}. Pourquoi vous arrêter en si bon chemin ?**")
                 .P("Avec Calypso, continuez à :")
                 .List("Anticiper vos entretiens et réduire les risques de panne.",
                       "Maîtriser vos dépenses et vos consommations de carburant.",
                       "Être alerté avant vos échéances administratives.",
                       "Bénéficier de l'intelligence artificielle pour mieux anticiper vos besoins de maintenance.",
                       "Piloter votre flotte grâce à des tableaux de bord et des rapports détaillés.")
                 .Price(c.EntryPrice, "bénéficiez d'une solution complète pour optimiser la gestion de votre parc automobile.")
                 .P("**Activez votre abonnement dès aujourd'hui et poursuivez votre expérience sans interruption, en conservant toutes vos données.**")
                 .Button("Choisir mon abonnement")
                 .P($"Notre équipe reste à votre disposition pour vous accompagner : {ContactAddress}.");
                return b.Build($"Votre essai Calypso se termine {when}. Continuez à maîtriser votre flotte !", Bientot, c.BaseUrl,
                    $"Votre période d'essai gratuit se termine le {expiry}. Choisissez un abonnement pour continuer sans interruption.");
            }

            case R.TrialEnded:
                b.P("Votre période d'essai gratuit de Calypso est arrivée à son terme.")
                 .P("Nous espérons que cette expérience vous a permis de découvrir les avantages d'une gestion intelligente et centralisée de votre parc automobile.")
                 .P("**Votre accès est actuellement suspendu, mais vos données sont conservées.**")
                 .P("Ne perdez pas les bénéfices de votre expérience. En activant votre abonnement, retrouvez votre environnement de travail et continuez à optimiser la gestion de votre flotte.")
                 .Price(c.EntryPrice, "faites de Calypso votre partenaire au quotidien pour maîtriser vos coûts, anticiper vos entretiens et améliorer vos performances.")
                 .Button("Activer mon abonnement")
                 .P($"Vous avez une question ou besoin d'accompagnement ? Notre équipe reste à votre entière disposition : {ContactAddress}.");
                return b.Build("Votre essai Calypso est terminé. L'aventure peut continuer !", Bientot, c.BaseUrl,
                    $"Votre accès est suspendu, vos données sont conservées jusqu'au {deletion}. Activez votre abonnement pour continuer.");

            case R.TrialFollowUp1:
                b.P($"Cela fait maintenant {(daysSince == 7 ? "une semaine" : Days(daysSince))} que votre période d'essai Calypso est terminée.")
                 .P($"Vos données sont toujours conservées jusqu'au **{deletion}** et votre environnement de travail est prêt à être réactivé. Passé cette date, vos données métier seront définitivement supprimées, sauf demande de restitution.")
                 .P("**Un entretien oublié, une échéance dépassée ou une réparation imprévue peuvent coûter bien plus cher qu'un abonnement Calypso.**")
                 .Price(c.EntryPrice, "bénéficiez d'une solution complète pour maîtriser vos dépenses, anticiper vos entretiens et optimiser la gestion de votre flotte grâce à l'intelligence artificielle.")
                 .Button("Réactiver mon compte")
                 .P($"Vous hésitez encore ? Notre équipe est disponible pour répondre à vos questions et vous accompagner : {ContactAddress}.");
                return b.Build("Votre parc automobile mérite une gestion plus intelligente", Bientot, c.BaseUrl,
                    $"Vos données sont conservées jusqu'au {deletion}. Réactivez votre compte pour les retrouver.");

            case R.TrialFollowUp2:
                b.P("Vous avez testé Calypso, mais vous n'avez pas encore activé votre abonnement.")
                 .P("**Et si vous faisiez de la gestion de votre parc automobile un véritable levier d'économies ?**")
                 .P("Avec Calypso, vous pouvez :")
                 .List("Anticiper les pannes grâce à la maintenance préventive et à l'intelligence artificielle.",
                       "Identifier les véhicules les plus coûteux.",
                       "Contrôler vos dépenses et vos consommations de carburant.",
                       "Ne plus oublier vos échéances administratives.")
                 .Price(c.EntryPrice, "sans installation de matériel.", "Le tout à partir de")
                 .P($"Votre environnement Calypso et vos données sont conservés jusqu'au **{deletion}**. Réactivez votre compte avant cette date pour retrouver l'ensemble de vos informations.")
                 .Button("Réactiver mon compte")
                 .P($"Notre équipe reste à votre disposition pour toute question : {ContactAddress}.");
                return b.Build("Il n'est pas trop tard pour reprendre le contrôle de votre flotte", Bientot, c.BaseUrl,
                    $"Vos données sont conservées jusqu'au {deletion}. Réactivez votre compte avant cette date.");

            case R.TrialLastNotice:
                b.P("Votre période d'essai Calypso est terminée et votre compte n'a pas encore été réactivé.")
                 .P($"Nous souhaitons vous informer que votre environnement de travail et les données enregistrées pendant votre essai seront définitivement supprimés le **{deletion}**.")
                 .P($"**{Remaining(daysToDeletion)} pour réactiver votre compte et conserver vos informations.**")
                 .Price(c.EntryPrice, "retrouvez l'ensemble des fonctionnalités de Calypso pour maîtriser vos coûts, anticiper vos entretiens et optimiser la gestion de votre parc automobile.")
                 .Button("Réactiver mon compte")
                 .P($"Si vous souhaitez récupérer vos données sans souscrire à un abonnement, contactez notre équipe avant cette échéance exclusivement par e-mail à {ContactAddress}.")
                 .P("Nous serions ravis de vous accompagner dans la gestion de votre flotte.");
                return b.Build($"Dernier rappel – Votre environnement Calypso expire {In(daysToDeletion)}", Bientot, c.BaseUrl,
                    $"Vos données seront définitivement supprimées le {deletion}. Réactivez votre compte pour les conserver.");

            case R.RenewalIn7Days:
                b.P($"Nous vous informons que votre abonnement à la plateforme Calypso GPA arrive à échéance le **{expiry}**.")
                 .P("Afin de garantir la continuité de vos services et de conserver l'accès à l'ensemble de vos fonctionnalités, nous vous invitons à renouveler votre abonnement avant cette date.")
                 .P("Vous pouvez effectuer cette opération directement depuis votre espace Abonnement.")
                 .Button("Renouveler mon abonnement")
                 .P($"Nous vous remercions pour votre confiance et restons à votre disposition pour toute information complémentaire : {ContactAddress}.");
                return b.Build($"Calypso – Renouvellement de votre abonnement {In(daysToExpiry)}", Cordialement, c.BaseUrl,
                    $"Votre abonnement arrive à échéance le {expiry}. Pensez à le renouveler avant cette date.");

            case R.RenewalTomorrow:
                b.P($"Nous vous rappelons que votre abonnement à la plateforme Calypso GPA arrive à échéance {In(daysToExpiry)}, le **{expiry}**.")
                 .P("Afin d'assurer la continuité de votre service, nous vous invitons à procéder à son renouvellement depuis votre espace Abonnement.")
                 .Button("Renouveler mon abonnement")
                 .P($"Nous vous remercions pour votre fidélité et restons à votre entière disposition pour vous accompagner : {ContactAddress}.");
                return b.Build($"Calypso GPA – Votre abonnement arrive à échéance {In(daysToExpiry)}", Cordialement, c.BaseUrl,
                    $"Votre abonnement arrive à échéance le {expiry}. Renouvelez-le pour assurer la continuité du service.");

            case R.Expired:
            {
                var suspension = Date(step.ExpiresAtUtc.AddDays(SubscriptionPolicy.GraceDays));
                var grace = step.GraceDaysLeft ?? SubscriptionPolicy.GraceDays;
                b.P($"Nous vous informons que votre abonnement à la plateforme Calypso est arrivé à échéance {(daysSince == 0 ? "ce jour" : $"le {expiry}")}.")
                 .P("Afin de vous permettre de procéder à son renouvellement dans les meilleures conditions, nous maintenons exceptionnellement votre accès à l'ensemble des fonctionnalités pendant "
                    + (grace >= SubscriptionPolicy.GraceDays ? $"{grace} jours supplémentaires." : $"encore {Days(grace)}."))
                 .P($"Nous vous invitons à renouveler votre abonnement avant le **{suspension}**, afin d'éviter toute interruption de service.")
                 .Button("Renouveler mon abonnement")
                 .P("Nous vous remercions pour votre confiance et votre fidélité.")
                 .P($"Notre équipe reste à votre entière disposition pour vous accompagner : {ContactAddress}.");
                return b.Build("Calypso – Votre abonnement est arrivé à échéance", Cordialement, c.BaseUrl,
                    $"Renouvelez votre abonnement avant le {suspension} pour éviter la suspension de votre accès.");
            }

            case R.Suspended:
                b.P($"Votre abonnement à la plateforme Calypso est arrivé à échéance le {expiry} et le délai supplémentaire accordé pour son renouvellement est désormais écoulé.")
                 .P("En l'absence de renouvellement, votre accès à la plateforme est temporairement suspendu.")
                 .P($"**Nous vous rassurons : l'ensemble de vos données métier est conservé jusqu'au {deletion}.**")
                 .P("Vous pouvez réactiver votre accès à tout moment avant cette échéance en renouvelant votre abonnement directement depuis votre espace Abonnement.")
                 .Button("Réactiver mon abonnement")
                 .P($"Nous vous remercions pour votre confiance et restons à votre disposition pour faciliter cette démarche : {ContactAddress}.");
                return b.Build("Calypso – Suspension temporaire de votre accès", Cordialement, c.BaseUrl,
                    $"Votre accès est suspendu. Vos données sont conservées jusqu'au {deletion} : renouvelez pour les retrouver.");

            case R.FollowUp1:
                b.P("Votre abonnement à Calypso est arrivé à échéance il y a quelques jours et nous constatons qu'il n'a pas encore été renouvelé.")
                 .P("Nous souhaitons nous assurer que cette situation ne résulte pas d'une difficulté technique ou administrative.")
                 .P($"Sachez que votre environnement de travail et l'ensemble de vos données métier restent conservés jusqu'au **{deletion}**.")
                 .P("Vous pouvez renouveler votre abonnement et retrouver immédiatement l'ensemble de vos fonctionnalités dès la validation de votre règlement.")
                 .Button("Réactiver mon abonnement")
                 .P($"Notre équipe reste à votre disposition pour vous accompagner et répondre à vos éventuelles interrogations : {ContactAddress}.")
                 .P("Nous serions ravis de poursuivre notre collaboration.");
                return b.Build("Calypso – Reprenons ensemble la gestion de votre flotte", Cordialement, c.BaseUrl,
                    $"Votre abonnement n'a pas encore été renouvelé. Vos données sont conservées jusqu'au {deletion}.");

            case R.FollowUp2:
                b.P($"Cela fait maintenant {(daysSince == 30 ? "un mois" : Days(daysSince))} que votre abonnement à Calypso est arrivé à échéance.")
                 .P("Nous serions ravis de poursuivre notre collaboration et de vous accompagner à nouveau dans la gestion quotidienne de votre parc automobile.")
                 .P("Retrouvez vos historiques d'entretien, vos échéances, vos dépenses, vos tableaux de bord ainsi que nos fonctionnalités d'intelligence artificielle pour optimiser la gestion de votre flotte.")
                 .P($"**Vos données métier restent disponibles jusqu'au {deletion}.**")
                 .P("Un simple renouvellement vous permettra de retrouver votre environnement de travail, sans avoir à ressaisir vos informations.")
                 .Button("Réactiver mon abonnement")
                 .P($"Si vos besoins ont évolué ou si vous avez rencontré des difficultés dans l'utilisation de Calypso, nous serions heureux d'en échanger avec vous : {ContactAddress}.");
                return b.Build("Votre flotte évolue, Calypso reste à vos côtés", Cordialement, c.BaseUrl,
                    $"Vos données restent disponibles jusqu'au {deletion}. Un simple renouvellement suffit pour les retrouver.");

            case R.FollowUp3:
                b.P($"Cela fait maintenant {(daysSince == 60 ? "deux mois" : Days(daysSince))} que votre abonnement à Calypso est arrivé à échéance.")
                 .P("Chez Calypso, nous accordons une importance particulière à la satisfaction de nos clients et à l'amélioration continue de notre plateforme.")
                 .P("Nous aimerions connaître les raisons qui vous ont amené à ne pas renouveler votre abonnement :")
                 .List("Des fonctionnalités manquantes ?", "Des difficultés d'utilisation ?", "Une question de budget ?", "Une évolution de vos besoins ?")
                 .P($"Votre retour, même bref, nous serait particulièrement précieux. Merci de l'adresser à {ContactAddress}.")
                 .P($"Nous vous rappelons que vos données métier restent conservées jusqu'au **{deletion}** et que votre compte peut encore être réactivé.")
                 .Button("Réactiver mon abonnement")
                 .P("Que vous décidiez ou non de poursuivre notre collaboration, nous vous remercions pour votre confiance et pour le temps consacré à votre retour.");
                return b.Build("Votre avis compte pour nous – Calypso", Cordialement, c.BaseUrl,
                    $"Votre compte peut encore être réactivé : vos données sont conservées jusqu'au {deletion}.");

            case R.LastNotice:
                b.P($"Votre abonnement à Calypso n'ayant pas été renouvelé, nous souhaitons vous informer que votre environnement de travail et vos données métier seront définitivement supprimés le **{deletion}**.")
                 .P($"Conformément à notre politique de conservation des données, vous disposez encore {(daysToDeletion <= 0 ? "de la journée" : $"de **{Days(daysToDeletion)}**")} pour :")
                 .List("Renouveler votre abonnement et retrouver l'intégralité de votre environnement de travail.",
                       $"Demander la restitution de vos données par e-mail à {ContactAddress}.")
                 .Button("Réactiver mon abonnement")
                 .P("Passé cette échéance, et en l'absence de demande de restitution en cours, vos données métier seront supprimées et ne pourront plus être récupérées via la plateforme.")
                 .P("Nous tenons à vous remercier sincèrement pour la confiance que vous avez accordée à Calypso et espérons avoir l'occasion de vous accompagner à nouveau.");
                return b.Build("Calypso – Dernier avis avant suppression de vos données", Cordialement, c.BaseUrl,
                    $"Vos données seront définitivement supprimées le {deletion}. Renouvelez pour les conserver.");

            default:
                throw new ArgumentOutOfRangeException(nameof(step), step.Kind, "Étape sans modèle d'e-mail.");
        }
    }

    // ── Paiement ──

    public static SubscriptionEmail PaymentConfirmed(PaymentContext c)
    {
        string Date(DateTime? utc) => utc is DateTime d ? TimeZoneInfo.ConvertTimeFromUtc(d, c.Zone).ToString("d MMMM yyyy", Fr) : "—";
        var html = new Body(c.FirstName)
            .P("Nous vous confirmons la validation de votre règlement et vous remercions pour votre confiance.")
            .P("Votre abonnement à Calypso est actif.")
            .P("**Récapitulatif de votre abonnement :**")
            .List($"Société : {c.CompanyName}",
                  $"Formule : {CycleLabel(c.BillingCycle)}",
                  $"Nombre de véhicules : {c.VehicleCount}",
                  $"Date de début : {Date(c.StartsAtUtc)}",
                  $"Date d'expiration : {Date(c.ExpiresAtUtc)}",
                  $"Montant réglé : {c.Amount}")
            .P("Vous trouverez votre reçu en pièce jointe.")
            .Button("Accéder à Calypso")
            .P($"Nous vous souhaitons une excellente expérience avec Calypso et restons à votre disposition pour vous accompagner dans la gestion de votre parc automobile : {ContactAddress}.");
        return html.Build("Calypso – Confirmation de votre abonnement", Cordialement, c.BaseUrl,
            $"Votre règlement est validé. Votre abonnement est actif jusqu'au {Date(c.ExpiresAtUtc)}.", "/dashboard");
    }

    public static SubscriptionEmail PaymentRefused(string? firstName, string baseUrl) =>
        new Body(firstName)
            .P("Votre dernière tentative de règlement concernant votre abonnement Calypso n'a malheureusement pas abouti.")
            .P("Nous vous invitons à renouveler votre opération depuis votre espace Abonnement.")
            .Button("Réessayer mon paiement")
            .P($"Si vous rencontrez des difficultés lors du règlement, notre équipe reste à votre disposition pour vous accompagner : {ContactAddress}.")
            .P("Nous vous remercions pour votre confiance.")
            .Build("Calypso – Votre paiement n'a pas abouti", Cordialement, baseUrl,
                "Votre dernière tentative de règlement n'a pas abouti. Vous pouvez réessayer depuis l'écran Abonnement.");

    /// <summary>« 3 € », « 3,50 TND » : décimales seulement si elles existent.</summary>
    public static string Money(decimal amount, string currency)
    {
        var n = FormatFr.N(amount, amount == decimal.Truncate(amount) ? 0 : 2);
        return $"{n} {(currency.Equals("EUR", StringComparison.OrdinalIgnoreCase) ? "€" : currency.ToUpperInvariant())}";
    }

    public static string CycleLabel(string cycle) => cycle switch
    {
        "monthly" => "mensuelle",
        "quarterly" => "trimestrielle",
        "semiannual" => "semestrielle",
        "yearly" => "annuelle",
        _ => cycle
    };

    // ── Mise en forme ──

    private const string Bientot = "À très bientôt,";
    private const string Cordialement = "Bien cordialement,";

    private static string Days(int n) => n <= 1 ? "1 jour" : $"{n} jours";
    private static string In(int days) => days <= 0 ? "aujourd'hui" : days == 1 ? "demain" : $"dans {days} jours";
    private static string Remaining(int days) =>
        days <= 0 ? "C'est le dernier jour" : days == 1 ? "Il vous reste 1 jour" : $"Il vous reste {days} jours";

    private sealed class Body
    {
        private const string PStyle = "margin:0 0 14px;font-size:14px;color:#334155;line-height:1.6;";
        private readonly StringBuilder _html = new();
        private string _button = "";

        public Body(string? firstName) =>
            P(string.IsNullOrWhiteSpace(firstName) ? "Bonjour," : $"Bonjour {firstName.Trim()},");

        public Body P(string text)
        {
            _html.Append($"<p style=\"{PStyle}\">{Inline(text)}</p>");
            return this;
        }

        public Body List(params string[] items)
        {
            _html.Append("<ul style=\"margin:0 0 14px;padding-left:20px;font-size:14px;color:#334155;line-height:1.7;\">");
            foreach (var item in items) _html.Append($"<li>{Inline(item)}</li>");
            _html.Append("</ul>");
            return this;
        }

        public Body Price(string? price, string rest, string lead = "À partir de") =>
            price == null ? this : P($"{lead} **{price} par véhicule et par mois**, {rest}");

        public Body Button(string label)
        {
            _button = label;
            _html.Append("{{bouton}}");
            return this;
        }

        public SubscriptionEmail Build(string subject, string closing, string baseUrl, string bell, string path = R.ActionUrl)
        {
            P(closing);
            P("**L'équipe Calypso**");
            var button = $"<p style=\"margin:22px 0;\"><a href=\"{WebUtility.HtmlEncode(baseUrl.TrimEnd('/') + path)}\" "
                + "style=\"display:inline-block;padding:12px 28px;background:#4f46e5;color:#ffffff;text-decoration:none;border-radius:6px;font-weight:600;font-size:14px;\">"
                + $"{Inline(_button)}</a></p>";
            var html =
                "<!DOCTYPE html><html lang=\"fr\"><head><meta charset=\"utf-8\"></head>"
                + "<body style=\"margin:0;padding:0;background:#f1f5f9;font-family:Inter,system-ui,-apple-system,Arial,sans-serif;\">"
                + "<table width=\"100%\" cellpadding=\"0\" cellspacing=\"0\" style=\"background:#f1f5f9;padding:32px 0;\"><tr><td align=\"center\">"
                + "<table width=\"600\" cellpadding=\"0\" cellspacing=\"0\" style=\"max-width:600px;background:#ffffff;border-radius:12px;overflow:hidden;\">"
                + "<tr><td style=\"background:#1e3a5f;padding:22px 30px;color:#ffffff;font-size:20px;font-weight:700;\">Calypso</td></tr>"
                + $"<tr><td style=\"padding:28px 30px 10px;\">{_html.Replace("{{bouton}}", button)}</td></tr>"
                + $"<tr><td style=\"padding:18px 30px 26px;border-top:1px solid #e2e8f0;font-size:11px;color:#64748b;line-height:1.5;\">{Inline(Footer)}</td></tr>"
                + "</table></td></tr></table></body></html>";
            return new SubscriptionEmail(subject, html, bell);
        }

        // Tout est échappé AVANT le gras : un nom de société ou de personne n'injecte rien dans le message.
        private static string Inline(string text) =>
            Regex.Replace(WebUtility.HtmlEncode(text), @"\*\*(.+?)\*\*", "<strong>$1</strong>");
    }
}
