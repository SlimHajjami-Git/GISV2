using GisAPI.Application.Common;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;

namespace GisAPI.Services;

/// <summary>
/// Reçu de règlement joint à la confirmation de paiement. PAS une facture : la numérotation légale,
/// l'identité fiscale de l'émetteur et la TVA ne sont définies nulle part dans l'application, et le
/// document le dit. À remplacer quand ces mentions seront fournies (règle n°19).
/// </summary>
public static class SubscriptionReceiptPdf
{
    public static byte[] Build(SubscriptionEmailTemplates.PaymentContext c, int orderId, DateTime paidAtUtc)
    {
        string Date(DateTime? utc) => utc is DateTime d ? TimeZoneInfo.ConvertTimeFromUtc(d, c.Zone).ToString("dd/MM/yyyy") : "—";
        var rows = new (string Label, string Value)[]
        {
            ("Société", c.CompanyName),
            ("Référence de la commande", $"#{orderId}"),
            ("Date du règlement", Date(paidAtUtc)),
            ("Formule", $"Calypso GPA, {SubscriptionEmailTemplates.CycleLabel(c.BillingCycle)}"),
            ("Nombre de véhicules", c.VehicleCount.ToString()),
            ("Période", $"du {Date(c.StartsAtUtc)} au {Date(c.ExpiresAtUtc)}"),
            ("Montant réglé", c.Amount),
        };

        return Document.Create(doc => doc.Page(page =>
        {
            page.Size(PageSizes.A4);
            page.Margin(45);
            page.DefaultTextStyle(t => t.FontSize(11).FontColor("#1e293b"));
            page.Header().PaddingBottom(24).Column(col =>
            {
                col.Item().Text("Calypso").FontSize(22).Bold().FontColor("#1e3a5f");
                col.Item().Text("Reçu de règlement").FontSize(15).SemiBold();
            });
            page.Content().Table(table =>
            {
                table.ColumnsDefinition(cd => { cd.RelativeColumn(2); cd.RelativeColumn(3); });
                foreach (var (label, value) in rows)
                {
                    table.Cell().BorderBottom(1).BorderColor("#e2e8f0").PaddingVertical(8).Text(label).FontColor("#64748b");
                    table.Cell().BorderBottom(1).BorderColor("#e2e8f0").PaddingVertical(8).Text(value).SemiBold();
                }
            });
            page.Footer().Text($"Ce reçu atteste votre règlement et ne constitue pas une facture. Contact : {SubscriptionEmailTemplates.ContactAddress}")
                .FontSize(9).FontColor("#64748b");
        })).GeneratePdf();
    }
}
